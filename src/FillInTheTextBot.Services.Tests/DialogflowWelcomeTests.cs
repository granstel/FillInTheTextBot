using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FillInTheTextBot.Models;
using FillInTheTextBot.Services.Configuration;
using FillInTheTextBot.Services.Rotation;
using Google.Api.Gax.Grpc;
using Google.Cloud.Dialogflow.V2;
using GranSteL.Tools.ScopeSelector;
using Moq;
using NUnit.Framework;

namespace FillInTheTextBot.Services.Tests
{
    [TestFixture]
    public class DialogflowWelcomeTests
    {
        [TestCase(-1, true, true, "", "EasyWelcome", true)]
        [TestCase(0, true, true, "", "EasyWelcomeNewText", true)]
        [TestCase(259199, true, true, "", "EasyWelcomeNewText", true)]
        [TestCase(259200, true, true, "", "EasyWelcome", true)]
        [TestCase(0, false, true, "", "Welcome", false)]
        [TestCase(0, true, false, "", "EasyWelcome", false)]
        [TestCase(0, true, false, "да", null, false)]
        [TestCase(259200, true, false, "event:EasyWelcomeNewText", null, false)]
        public async Task GetResponseAsync_WelcomeCampaign_UsesOneRequestAndChecksDateOnlyForReturningUserGreeting(
            int elapsedSeconds, bool isOldUser, bool newSession, string text, string expectedEvent, bool readsClock)
        {
            var scope = new ScopeContext("verification", false);
            scope.TryAddParameter(nameof(DialogflowConfiguration.ProjectId), "synthetic-verification");
            scope.TryAddParameter(nameof(DialogflowConfiguration.LanguageCode), "ru");
            var client = new Mock<SessionsClient>(MockBehavior.Strict);
            DetectIntentRequest sent = null;
            client.Setup(c => c.DetectIntentAsync(It.IsAny<DetectIntentRequest>(), It.IsAny<CallSettings>()))
                .Callback<DetectIntentRequest, CallSettings>((request, _) => sent = request)
                .ReturnsAsync(new DetectIntentResponse { QueryResult = new QueryResult() });
            var selector = new ScopesSelector<SessionsClient>([scope], _ => client.Object);

            var sources = new RotationSources
            {
                StoryFiles = ["34-Story-text1.json", "34-Story-text2.json"],
                RulesJson = """
                    {
                      "campaigns": [
                        { "id": "welcome", "from": "2026-12-01", "to": "2026-12-03", "texts": ["text-34-1"], "welcome": true }
                      ]
                    }
                    """
            };
            Assert.That(RotationSnapshot.TryCreate(sources, out var snapshot, out var errors), Is.True, string.Join(", ", errors));
            var store = new RotationStore();
            store.Apply(snapshot);
            var clock = new Mock<TimeProvider>();
            var startsAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(3));
            clock.Setup(time => time.GetUtcNow()).Returns(startsAt.ToUniversalTime().AddSeconds(elapsedSeconds));
            var rotation = new StoryRotation(store, new RotationConfiguration(), new Random(1), clock.Object);
            var target = new DialogflowService(selector, null, rotation);

            await target.GetResponseAsync(new Request
            {
                Source = Source.Yandex,
                ScopeKey = scope.ScopeId,
                SessionId = "synthetic-session",
                IsOldUser = isOldUser,
                NewSession = newSession,
                Text = text
            });

            client.Verify(c => c.DetectIntentAsync(It.IsAny<DetectIntentRequest>(), It.IsAny<CallSettings>()), Times.Once);
            clock.Verify(time => time.GetUtcNow(), readsClock ? Times.Once() : Times.Never());
            Assert.That(sent.QueryInput.Event?.Name, Is.EqualTo(expectedEvent));
            Assert.That(sent.QueryInput.Event?.Parameters?.Fields.GetValueOrDefault("textKey")?.StringValue,
                Is.EqualTo(expectedEvent == "EasyWelcomeNewText" ? "text-34-1" : null));
        }
    }
}
