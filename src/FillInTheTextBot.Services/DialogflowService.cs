using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Google.Cloud.Dialogflow.V2;
using Grpc.Core;
using System.Linq;
using FillInTheTextBot.Services.Configuration;
using FillInTheTextBot.Services.Rotation;
using Google.Protobuf.WellKnownTypes;
using GranSteL.Tools.ScopeSelector;
using InternalModels = FillInTheTextBot.Models;
using FillInTheTextBot.Services.Mapping;

namespace FillInTheTextBot.Services
{
    public class DialogflowService : IDialogflowService
    {
        internal const string DetectIntentActivityName = "Dialogflow DetectIntent";

        private const string EventKey = "event:";
        private const string StartCommand = "/start";
        private const string ErrorCommand = "/error";

        private const string WelcomeEventName = "Welcome";
        private const string EasyWelcomeEventName = "EasyWelcome";
        private const string EasyWelcomeNewTextEventName = "EasyWelcomeNewText";
        private const string ErrorEventName = "Error";

        private const int MaximumRequestTextLength = 25;

        private readonly Dictionary<string, string> _commandDictionary = new()
        {
            {StartCommand, WelcomeEventName},
            {ErrorCommand, ErrorEventName}
        };

        private readonly ScopesSelector<SessionsClient> _sessionsClientSelector;
        private readonly ScopesSelector<ContextsClient> _contextsClientSelector;
        private readonly StoryRotation _storyRotation;

        private readonly Dictionary<InternalModels.Source, Func<InternalModels.Request, string, EventInput>> _eventResolvers;

        public DialogflowService(
            ScopesSelector<SessionsClient> sessionsClientSelector,
            ScopesSelector<ContextsClient> contextsClientSelector,
            StoryRotation storyRotation)
        {
            _sessionsClientSelector = sessionsClientSelector;
            _contextsClientSelector = contextsClientSelector;
            _storyRotation = storyRotation;

            _eventResolvers = new Dictionary<InternalModels.Source, Func<InternalModels.Request, string, EventInput>>
            {
                {InternalModels.Source.Yandex, DefaultWelcomeEventResolve}
            };
        }

        public Task<InternalModels.Dialog> GetResponseAsync(string text, string sessionId, string scopeKey)
        {
            return GetResponseAsync(text, sessionId, scopeKey, null);
        }

        public async Task<InternalModels.Dialog> GetResponseAsync(string text, string sessionId, string scopeKey,
            IEnumerable<InternalModels.Context> requiredContexts)
        {
            var request = new InternalModels.Request
            {
                Text = text,
                SessionId = sessionId,
                ScopeKey = scopeKey
            };

            if (requiredContexts != null)
            {
                request.RequiredContexts.AddRange(requiredContexts);
            }

            return await GetResponseAsync(request);
        }

        public async Task<InternalModels.Dialog> GetResponseAsync(InternalModels.Request request)
        {
            using (Tracing.Trace())
            {
                var dialog = await _sessionsClientSelector.Invoke((sessionClient, context) 
                    => GetResponseInternalAsync(request, sessionClient, context), request.ScopeKey);

                return dialog;
            }
        }

        public async Task SetContextAsync(string sessionId, string scopeKey, string contextName, int lifeSpan = 1,
            IDictionary<string, string> parameters = null)
        {
            using (Tracing.Trace())
            {
                await _contextsClientSelector.Invoke((client, context) =>
                    SetContextInternalAsync(client, sessionId, context, contextName, lifeSpan, parameters), scopeKey);
            }
        }

        private async Task<InternalModels.Dialog> GetResponseInternalAsync(InternalModels.Request request, SessionsClient client, ScopeContext context)
        {
            using (Tracing.Trace(a => a.SetTag(nameof(context.ScopeId), context.ScopeId), "Get response from Dialogflow"))
            {
                MetricsCollector.Increment("dialogflow_DetectIntent_scope", context.ScopeId);

                context.TryGetParameterValue(nameof(DialogflowConfiguration.ProjectId), out string projectId);
                context.TryGetParameterValue(nameof(DialogflowConfiguration.LanguageCode), out string languageCode);
                context.TryGetParameterValue(nameof(DialogflowConfiguration.Region), out string region);

                var intentRequest = CreateQuery(request, projectId, languageCode, region);

                DetectIntentResponse intentResponse;

                using (var activity = Tracing.Trace(a => a
                    .SetTag(nameof(context.ScopeId), context.ScopeId)
                    .SetTag("rpc.system", "grpc")
                    .SetTag("rpc.service", "google.cloud.dialogflow.v2.Sessions")
                    .SetTag("rpc.method", "DetectIntent"), DetectIntentActivityName))
                {
                    try
                    {
                        intentResponse = await client.DetectIntentAsync(intentRequest).ConfigureAwait(false);
                        activity?.SetTag("rpc.grpc.status_code", 0);
                    }
                    catch (Exception e)
                    {
                        activity?.SetStatus(ActivityStatusCode.Error);
                        activity?.SetTag("error.type", e.GetType().FullName);

                        if (e is RpcException rpcException)
                        {
                            activity?.SetTag("rpc.grpc.status_code", (int)rpcException.StatusCode);
                        }

                        throw;
                    }
                }

                var queryResult = intentResponse.QueryResult;

                var response = queryResult.ToDialog();

                MetricsCollector.Increment("intent", response.IntentName ?? string.Empty);

                response.ScopeKey = context.ScopeId;

                return response;
            }
        }

        private async Task SetContextInternalAsync(ContextsClient client, string sessionId, ScopeContext scopeContext, string contextName, int lifeSpan = 1, IDictionary<string, string> parameters = null)
        {
            using (var activity = Tracing.Trace(a => a
                .SetTag(nameof(scopeContext.ScopeId), scopeContext.ScopeId)
                .SetTag("rpc.system", "grpc")
                .SetTag("rpc.service", "google.cloud.dialogflow.v2.Contexts")
                .SetTag("rpc.method", "CreateContext")))
            {
                scopeContext.TryGetParameterValue(nameof(DialogflowConfiguration.ProjectId), out string projectId);
                scopeContext.TryGetParameterValue(nameof(DialogflowConfiguration.Region), out string region);

                var session = CreateSession(projectId, region, sessionId);

                var context = GetContext(projectId, region, session, contextName, lifeSpan, parameters);

                MetricsCollector.Increment("dialogflow_CreateContext_scope", scopeContext.ScopeId);

                try
                {
                    await client.CreateContextAsync(session, context).ConfigureAwait(false);
                    activity?.SetTag("rpc.grpc.status_code", 0);
                }
                catch (Exception e)
                {
                    activity?.SetStatus(ActivityStatusCode.Error);
                    activity?.SetTag("error.type", e.GetType().FullName);

                    if (e is RpcException rpcException)
                    {
                        activity?.SetTag("rpc.grpc.status_code", (int)rpcException.StatusCode);
                    }

                    throw;
                }
            }
        }

        private DetectIntentRequest CreateQuery(InternalModels.Request request, string projectId, string languageCode,
            string region)
        {
            using (Tracing.Trace())
            {
                var session = CreateSession(projectId, region, request.SessionId);

                var eventInput = ResolveEvent(request, languageCode);
                var query = new QueryInput();

                if (eventInput != null)
                {
                    query.Event = eventInput;
                }
                else
                {
                    var text = request.Text;
                    if (text?.Length > MaximumRequestTextLength)
                    {
                        text = text.Substring(0, MaximumRequestTextLength);
                    }

                    query.Text = new TextInput
                    {
                        Text = text ?? string.Empty,
                        LanguageCode = languageCode
                    };
                }

                var intentRequest = new DetectIntentRequest
                {
                    SessionAsSessionName = session,
                    QueryInput = query,
                    QueryParams = new QueryParameters
                    {
                        ResetContexts = request.ResetContexts
                    }
                };

                var contexts = request.RequiredContexts.Select(c =>
                    GetContext(projectId, region, session, c.Name, c.LifeSpan, c.Parameters)).ToList();

                intentRequest.QueryParams.Contexts.AddRange(contexts);

                return intentRequest;
            }
        }

        private EventInput ResolveEvent(InternalModels.Request request, string languageCode)
        {
            using (Tracing.Trace())
            {
                EventInput result;

                var sourceMessenger = request?.Source;

                if (sourceMessenger != null && _eventResolvers.TryGetValue(sourceMessenger.Value, out var resolver))
                {
                    result = resolver(request, languageCode);
                }
                else
                {
                    result = EventByCommand(request?.Text, languageCode);
                }

                return result;
            }
        }

        private EventInput EventByCommand(string requestText, string languageCode)
        {
            using (Tracing.Trace())
            {
                var result = default(EventInput);

                _commandDictionary.TryGetValue(requestText, out var eventName);

                var splitted = requestText.Split(new[] { EventKey }, StringSplitOptions.None);

                if (splitted.Length == 2)
                {
                    eventName = splitted.LastOrDefault();
                }

                if (!string.IsNullOrEmpty(eventName)
                    && !string.Equals(eventName, EasyWelcomeNewTextEventName, StringComparison.OrdinalIgnoreCase))
                {
                    result = GetEvent(eventName, languageCode);
                }

                return result;
            }
        }

        private EventInput GetEvent(string name, string languageCode)
        {
            return new EventInput
            {
                Name = name,
                LanguageCode = languageCode
            };
        }

        private EventInput DefaultWelcomeEventResolve(InternalModels.Request request, string languageCode)
        {
            using (Tracing.Trace())
            {
                EventInput result;

                // ReSharper disable once ConvertIfStatementToConditionalTernaryExpression
                if (string.IsNullOrEmpty(request.Text))
                {
                    if (request.IsOldUser)
                    {
                        result = GetReturningUserWelcome(request, languageCode);
                    }
                    else
                    {
                        result = GetEvent(WelcomeEventName, languageCode);
                    }
                }
                else
                {
                    result = EventByCommand(request.Text, languageCode);
                }

                return result;
            }
        }

        private EventInput GetReturningUserWelcome(InternalModels.Request request, string languageCode)
        {
            var textKey = request.NewSession == true ? _storyRotation.GetWelcomeStoryEvent() : null;
            if (textKey is null)
            {
                return GetEvent(EasyWelcomeEventName, languageCode);
            }

            var welcome = GetEvent(EasyWelcomeNewTextEventName, languageCode);
            welcome.Parameters = new Struct { Fields = { ["textKey"] = Value.ForString(textKey) } };
            return welcome;
        }

        private SessionName CreateSession(string projectId, string locationId, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(locationId))
            {
                return SessionName.FromProjectSession(projectId, sessionId);
            }

            return SessionName.FromProjectLocationSession(projectId, locationId, sessionId);
        }

        private ContextName CreateContext(string projectId, string locationId, string sessionId, string contextId)
        {
            if (string.IsNullOrWhiteSpace(locationId))
            {
                return ContextName.FromProjectSessionContext(projectId, sessionId, contextId);
            }

            return ContextName.FromProjectLocationSessionContext(projectId, locationId, sessionId, contextId);
        }

        private Context GetContext(string projectId, string region, SessionName sessionName, string contextId,
            int lifeSpan = 1, IDictionary<string, string> parameters = null)
        {
            using (Tracing.Trace())
            {
                var contextName = CreateContext(projectId, region, sessionName.SessionId, contextId);
                
                var context = new Context
                {
                    ContextName = contextName,
                    LifespanCount = lifeSpan
                };

                if (parameters?.Any() == true)
                {
                    context.Parameters = new Google.Protobuf.WellKnownTypes.Struct();

                    foreach (var parameter in parameters)
                    {
                        var value = new Google.Protobuf.WellKnownTypes.Value
                        {
                            StringValue = parameter.Value
                        };

                        context.Parameters.Fields.Add(parameter.Key, value);
                    }
                }

                return context;
            }
        }
    }
}
