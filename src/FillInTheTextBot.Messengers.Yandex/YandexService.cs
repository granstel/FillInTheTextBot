using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FillInTheTextBot.Services;
using Microsoft.Extensions.Logging;
using Yandex.Dialogs.Models;
using Yandex.Dialogs.Models.Input;

namespace FillInTheTextBot.Messengers.Yandex
{
    public class YandexService : MessengerService<InputModel, OutputModel>, IYandexService
    {
        private const string PingCommand = "ping";
        private const string PongResponse = "pong";

        public YandexService(
            ILogger<YandexService> log,
            IConversationService conversationService) : base(log, conversationService)
        {
        }

        protected override Models.Request Before(InputModel input)
        {
            var request = input.ToRequest();

            if (request is not null && !IsPing(request))
            {
                YandexMetrics.RecordRequest(input.Meta?.Timezone);
            }

            input.TryGetFromUserState(Models.Request.IsOldUserKey, out bool isOldUser);

            request.IsOldUser = isOldUser;

            if (input.TryGetFromUserState(Models.Response.NextTextIndexStorageKey, out object nextTextIndex) != true)
            {
                input.TryGetFromApplicationState(Models.Response.NextTextIndexStorageKey, out nextTextIndex);
            }

            request.NextTextIndex = Convert.ToInt32(nextTextIndex);

            if (input.TryGetFromUserState(Models.Response.RotationStateStorageKey, out string rotationState) != true)
            {
                input.TryGetFromApplicationState(Models.Response.RotationStateStorageKey, out rotationState);
            }

            request.RotationState = rotationState;

            input.TryGetFromSessionState(Models.Response.ScopeStorageKey, out string scopeKey);

            request.ScopeKey = scopeKey;

            var contexts = GetContexts(input);

            request.RequiredContexts.AddRange(contexts);

            return request;
        }

        private static bool IsPing(Models.Request request) =>
            PingCommand.Equals(request.Text, StringComparison.InvariantCultureIgnoreCase);

        protected override Models.Response ProcessCommand(Models.Request request)
        {
            Models.Response response = null;

            if (IsPing(request))
            {
                response = new Models.Response { Text = PongResponse };
            }

            return response;
        }

        protected override Task<OutputModel> AfterAsync(InputModel input, Models.Response response)
        {
            var output = response.ToOutput();

            output = input.FillOutput(output);

            output.AddToUserState(Models.Request.IsOldUserKey, true);

            output.AddToUserState(Models.Response.NextTextIndexStorageKey, response.NextTextIndex);
            output.AddToApplicationState(Models.Response.NextTextIndexStorageKey, response.NextTextIndex);

            output.AddToUserState(Models.Response.RotationStateStorageKey, response.RotationState);
            output.AddToApplicationState(Models.Response.RotationStateStorageKey, response.RotationState);

            output.AddToSessionState(Models.Response.ScopeStorageKey, response.ScopeKey);

            output.AddAnalyticsEvent(Models.Response.ScopeStorageKey, new Dictionary<string, object> { { Models.Response.ScopeStorageKey, response.ScopeKey } });

            return Task.FromResult(output);
        }

        private ICollection<Models.Context> GetContexts(InputModel input)
        {
            var contexts = new List<Models.Context>();

            if (input.IsNavigator())
            {
                contexts.Add(new Models.Context
                {
                    Name = "navigator",
                    LifeSpan = 2
                });
            }

            if (input.IsCanShowAdvertising())
            {
                contexts.Add(new Models.Context
                {
                    Name = "advertising",
                    LifeSpan = 2
                });
            }

            return contexts;
        }
    }
}
