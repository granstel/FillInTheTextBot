using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AutoFixture;
using FillInTheTextBot.Models;
using FillInTheTextBot.Services.Mapping;
using Intent = Google.Cloud.Dialogflow.V2.Intent;
using QueryResult = Google.Cloud.Dialogflow.V2.QueryResult;
using Struct = Google.Protobuf.WellKnownTypes.Struct;
using Moq;
using NUnit.Framework;

namespace FillInTheTextBot.Services.Tests
{
    public partial class ConversationServiceTests
    {
        #region CancelsSlotFilling

        [Test]
        public async Task GetResponseAsync_CancelsSlotFilling_AppendsAnswerAndReplacesButtons()
        {
            var dialog = new Dialog
            {
                Response = "Первый",
                CancelsSlotFilling = true,
                Buttons = new[] { new Button { Text = "Старая" } }
            };

            SetupDialog(dialog);

            var cancelsDialog = new Dialog
            {
                Response = "Второй",
                Buttons = new[] { new Button { Text = "Новая" } }
            };

            _dialogflowService
                .Setup(s => s.GetResponseAsync("event:CancelsSlotFilling", It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(cancelsDialog);


            var result = await _target.GetResponseAsync(new Request());


            Assert.That(result.Text, Is.EqualTo("Первый Второй"));
            Assert.That(result.Buttons.Single().Text, Is.EqualTo("Новая"));
        }

        [Test]
        public async Task GetResponseAsync_NoCancelsSlotFilling_NoAdditionalRequest()
        {
            SetupDialog(new Dialog { Response = "Первый" });


            var result = await _target.GetResponseAsync(new Request());


            Assert.That(result.Text, Is.EqualTo("Первый"));
            _dialogflowService.Verify(s => s.GetResponseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        #endregion CancelsSlotFilling

        #region ResetContexts

        [Test]
        public async Task GetResponseAsync_TextFromResetContextWords_ResetContextsIsTrue()
        {
            _configuration.ResetContextWords = new[] { "помощь", "выход" };

            SetupDialog(new Dialog());

            var request = new Request { Text = "ПОМОЩЬ" };


            await _target.GetResponseAsync(request);


            Assert.That(request.ResetContexts, Is.True, "Сравнение слов сброса должно быть регистронезависимым");
        }

        [Test]
        public async Task GetResponseAsync_TextIsNotResetWord_ResetContextsIsFalse()
        {
            _configuration.ResetContextWords = new[] { "помощь" };

            SetupDialog(new Dialog());

            var request = new Request { Text = _fixture.Create<string>() };


            await _target.GetResponseAsync(request);


            Assert.That(request.ResetContexts, Is.False);
        }

        #endregion ResetContexts

        #region saveToRepeat

        [Test]
        public async Task GetResponseAsync_SaveToRepeatAction_SetsSavedTextContext()
        {
            var dialog = new Dialog
            {
                Action = "saveToRepeat",
                ParametersIncomplete = false,
                Response = "История"
            };

            SetupDialog(dialog);

            var request = new Request
            {
                SessionId = _fixture.Create<string>(),
                ScopeKey = _fixture.Create<string>()
            };


            await _target.GetResponseAsync(request);

            // SetContextAsync вызывается без ожидания (fire-and-forget)
            await WaitForAsync(() => _dialogflowService.Invocations.Any(i => i.Method.Name == nameof(IDialogflowService.SetContextAsync)));


            _dialogflowService.Verify(s => s.SetContextAsync(
                request.SessionId,
                request.ScopeKey,
                "savedText",
                5,
                It.Is<IDictionary<string, string>>(p => p["text"] == "История" && p["alternativeText"] == "История")), Times.Once);
        }

        [TestCase("2026-12-31T20:57:10Z", "countdown", "celebration")]
        [TestCase("2026-12-31T21:00:00Z", "openingAfterMidnight", "celebrationAfterMidnight")]
        [TestCase("2026-12-30T21:00:00Z", "countdown", "celebration", "1440 минут")]
        [TestCase("2026-12-30T20:00:00Z", "opening", "celebration")]
        public async Task GetResponseAsync_NewYearGuest_SavesLocalWordingForRepeat(
            string utc, string opening, string celebration, string minutes = "3 минуты")
        {
            _time.Setup(t => t.GetUtcNow()).Returns(DateTimeOffset.Parse(utc));
            var dialog = ReadNewYearGuestDialog();
            SetupDialog(dialog);
            var request = new Request { TimeZoneId = "Europe/Moscow", Source = Source.Yandex };

            var result = await _target.GetResponseAsync(request);

            var phrases = dialog.Payload[Source.Default].StoryPhrases;
            Assert.That(result.Text, Does.Contain(phrases[opening].Replace("{{minutes}}", minutes)));
            Assert.That(result.Text, Does.Contain(phrases[celebration]));
            Assert.That(result.Text, Does.Not.Contain("{"));
            Assert.That(result.Text.Length, Is.LessThanOrEqualTo(1024));
            Assert.That(result.AlternativeText, Does.Not.Contain("{"));
            Assert.That(result.AlternativeText, Does.Not.Contain("🎉"));
            _dialogflowService.Verify(s => s.SetContextAsync(
                request.SessionId, request.ScopeKey, "savedText", 5,
                It.Is<IDictionary<string, string>>(p => p["text"] == result.Text && p["alternativeText"] == result.AlternativeText)), Times.Once);
        }

        private static Dialog ReadNewYearGuestDialog()
        {
            var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "src", "FillInTheTextBot.slnx")))
            {
                root = root.Parent;
            }

            var path = Path.Combine(root.FullName, "Dialogflow", "FillInTheTextBot-eu", "intents", "62-NewYearGuest-text.json");
            using var intent = JsonDocument.Parse(File.ReadAllText(path));
            var response = intent.RootElement.GetProperty("responses")[0];
            var messages = response.GetProperty("messages").EnumerateArray().ToArray();
            var speech = messages.Single(m => m.GetProperty("type").GetString() == "0").GetProperty("speech")[0].GetString();
            var payload = messages.Single(m => m.GetProperty("type").GetString() == "4").GetProperty("payload");

            // Dialogflow ES снимает один слой фигурных скобок в тексте и в payload.
            static string Unescape(string value) => Regex.Replace(value, @"\{(\{+\w+\}+)\}", "$1");

            var customPayload = Struct.Parser.ParseJson(payload.GetRawText());
            var phrases = customPayload.Fields["Default"].StructValue.Fields["StoryPhrases"].StructValue;
            foreach (var phrase in phrases.Fields.Values)
            {
                phrase.StringValue = Unescape(phrase.StringValue);
            }

            Assert.That(phrases.Fields["countdown"].StringValue, Does.Contain("{{minutes}}"));
            return new QueryResult
            {
                Intent = new Intent { DisplayName = intent.RootElement.GetProperty("name").GetString() },
                Action = response.GetProperty("action").GetString(),
                AllRequiredParamsPresent = true,
                FulfillmentText = Regex.Replace(Unescape(speech), @"\$\w+", new string('я', 25)),
                FulfillmentMessages = { new Intent.Types.Message { Payload = customPayload } }
            }.ToDialog();
        }

        [Test]
        public async Task GetResponseAsync_SaveToRepeatWithIncompleteParameters_ContextNotSet()
        {
            var dialog = new Dialog
            {
                Action = "saveToRepeat",
                ParametersIncomplete = true
            };

            SetupDialog(dialog);


            await _target.GetResponseAsync(new Request());


            _dialogflowService.Verify(s => s.SetContextAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IDictionary<string, string>>()), Times.Never);
        }

        [Test]
        public async Task GetResponseAsync_OtherAction_ContextNotSet()
        {
            SetupDialog(new Dialog { Action = "GetText", ParametersIncomplete = false });

            var texts = new[] { "text-1" };
            _cache.Setup(c => c.TryGet("Texts", out texts, It.IsAny<bool>())).Returns(true);

            _dialogflowService
                .Setup(s => s.GetResponseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<Context>>()))
                .ReturnsAsync(new Dialog());


            await _target.GetResponseAsync(new Request());


            _dialogflowService.Verify(s => s.SetContextAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IDictionary<string, string>>()), Times.Never);
        }

        #endregion saveToRepeat

        private static async Task WaitForAsync(System.Func<bool> condition, int timeoutMilliseconds = 5000)
        {
            var waited = 0;

            while (!condition() && waited < timeoutMilliseconds)
            {
                await Task.Delay(25);
                waited += 25;
            }
        }
    }
}
