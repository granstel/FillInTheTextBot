using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace FillInTheTextBot.Services.Tests
{
    [TestFixture]
    public class StoryComputationsTests
    {
        private const string BeachVacationFirstPart = "text-37-1";

        [Test]
        public void TryBuildContext_TextWithoutComputation_False()
        {
            var result = StoryComputations.TryBuildContext("text-99", new DateTime(2026, 6, 1), out var context);

            Assert.That(result, Is.False);
            Assert.That(context, Is.Null);
        }

        [Test]
        public void TryBuildContext_NullTextKey_False()
        {
            var result = StoryComputations.TryBuildContext(null, new DateTime(2026, 6, 1), out var context);

            Assert.That(result, Is.False);
            Assert.That(context, Is.Null);
        }

        [Test]
        public void TryBuildContext_CaseInsensitive()
        {
            var result = StoryComputations.TryBuildContext("TEXT-37-1", new DateTime(2026, 8, 29), out var context);

            Assert.That(result, Is.True);
            Assert.That(context, Is.Not.Null);
        }

        [Test]
        public void TryBuildContext_MidSummer_FillsContext()
        {
            // 1 июня 2026 → до 30 августа 90 дней
            var result = StoryComputations.TryBuildContext(BeachVacationFirstPart, new DateTime(2026, 6, 1), out var context);

            Assert.That(result, Is.True);
            Assert.That(context.Name, Is.EqualTo("summer-days"));
            Assert.That(context.LifeSpan, Is.EqualTo(2));
            Assert.That(context.Parameters["daysLeft"], Is.EqualTo("90"));
        }

        [Test]
        public void TryBuildContext_SeasonStart_May29_FillsContext()
        {
            // 29 мая — старт сезона: до 30 августа 93 дня
            var result = StoryComputations.TryBuildContext(BeachVacationFirstPart, new DateTime(2026, 5, 29), out var context);

            Assert.That(result, Is.True);
            Assert.That(context.Parameters["daysLeft"], Is.EqualTo("93"));
        }

        [Test]
        public void TryBuildContext_BeforeSeason_FallbackNoContext()
        {
            // 28 мая — ещё до старта сезона → фоллбэк-вопрос
            var result = StoryComputations.TryBuildContext(BeachVacationFirstPart, new DateTime(2026, 5, 28), out var context);

            Assert.That(result, Is.False);
            Assert.That(context, Is.Null);
        }

        [Test]
        public void TryBuildContext_NewYear_FallbackNoContext()
        {
            // 1 января — вне сезона → значение не передаётся, бот спрашивает число
            var result = StoryComputations.TryBuildContext(BeachVacationFirstPart, new DateTime(2027, 1, 1), out var context);

            Assert.That(result, Is.False);
            Assert.That(context, Is.Null);
        }

        [Test]
        public void TryBuildContext_DayBeforeEnd_One()
        {
            var result = StoryComputations.TryBuildContext(BeachVacationFirstPart, new DateTime(2026, 8, 29), out var context);

            Assert.That(result, Is.True);
            Assert.That(context.Parameters["daysLeft"], Is.EqualTo("1"));
        }

        [Test]
        public void TryBuildContext_EndOfSummer_FallbackNoContext()
        {
            // 30 августа: осталось меньше дня → значение не передаётся, срабатывает фоллбэк-вопрос
            var result = StoryComputations.TryBuildContext(BeachVacationFirstPart, new DateTime(2026, 8, 30), out var context);

            Assert.That(result, Is.False);
            Assert.That(context, Is.Null);
        }

        [Test]
        public void TryBuildContext_AfterSummer_FallbackNoContext()
        {
            var result = StoryComputations.TryBuildContext(BeachVacationFirstPart, new DateTime(2026, 9, 15), out var context);

            Assert.That(result, Is.False);
            Assert.That(context, Is.Null);
        }

        [Test]
        public void TryBuildContext_IgnoresTimeComponent()
        {
            var result = StoryComputations.TryBuildContext(BeachVacationFirstPart, new DateTime(2026, 8, 29, 23, 59, 0), out var context);

            Assert.That(result, Is.True);
            Assert.That(context.Parameters["daysLeft"], Is.EqualTo("1"));
        }

        private static readonly IReadOnlyDictionary<string, string> Phrases = new Dictionary<string, string>
        {
            ["opening"] = "Осталось несколько минут.",
            ["countdown"] = "Осталось {{minutes}}.",
            ["celebration"] = "Бьют часы!",
            ["openingAfterMidnight"] = "Уже январь!",
            ["celebrationAfterMidnight"] = "В небе фейерверк!"
        };

        [TestCase("2026-12-31T20:55:00Z", "Europe/Moscow", "5 минут")]
        [TestCase("2026-12-31T20:59:59Z", "Europe/Moscow", "1 минута")]
        [TestCase("2027-01-01T04:58:30Z", "America/New_York", "2 минуты")]
        [TestCase("2026-12-31T18:11:00Z", "Asia/Kathmandu", "4 минуты")]
        [TestCase("2026-12-31T23:39:00Z", "UTC", "21 минута")]
        [TestCase("2026-12-31T22:09:00Z", "UTC", "111 минут")]
        [TestCase("2026-12-31T23:46:00Z", "UTC", "14 минут")]
        [TestCase("2026-12-31T00:00:00Z", "UTC", "1440 минут")]
        [TestCase("2027-01-08T00:00:00Z", "UTC", "несколько минут")]
        [TestCase("2027-01-01T00:00:00Z", null, "несколько минут")]
        [TestCase("2026-12-30T23:59:00Z", "UTC", "несколько минут")]
        [TestCase("2026-12-31T23:59:00Z", "", "несколько минут")]
        [TestCase("2026-12-31T23:59:00Z", null, "несколько минут")]
        [TestCase("2026-12-31T23:59:00Z", "Invalid/Zone", "несколько минут")]
        public void ApplyNewYearPhrases_UsesLocalTime(string utc, string zone, string expected)
        {
            const string text = "{{opening}} Ещё несколько минут. {{celebration}} 🎉";

            var result = StoryComputations.ApplyNewYearPhrases(text, Phrases, zone, DateTimeOffset.Parse(utc));

            Assert.That(result, Is.EqualTo($"Осталось {expected}. Ещё несколько минут. Бьют часы! 🎉"));
        }

        [TestCase("2026-12-31T20:55:00Z", "Asia/Yekaterinburg")]
        [TestCase("2026-12-31T21:00:00Z", "Europe/Moscow")]
        [TestCase("2027-01-01T04:58:30Z", "Europe/Moscow")]
        [TestCase("2027-01-07T23:59:59Z", "UTC")]
        public void ApplyNewYearPhrases_AfterLocalMidnight_ReplacesOpeningAndChimes(string utc, string zone)
        {
            const string text = "{{opening}} Ты сидишь у ёлки.\r\n{{celebration}} 🎉 Вы загадали желания.";

            var result = StoryComputations.ApplyNewYearPhrases(text, Phrases, zone, DateTimeOffset.Parse(utc));

            Assert.That(result, Is.EqualTo("Уже январь! Ты сидишь у ёлки.\r\nВ небе фейерверк! 🎉 Вы загадали желания."));
        }

        [Test]
        public void ApplyNewYearPhrases_DoesNotExpandTokensInAnswers()
        {
            const string text = "{{opening}} Подарок — {{opening}} и {{celebration}}.\n{{celebration}} 🎉";

            var result = StoryComputations.ApplyNewYearPhrases(text, Phrases, "UTC", DateTimeOffset.Parse("2027-01-01T00:00:00Z"));

            Assert.That(result, Is.EqualTo("Уже январь! Подарок — {{opening}} и {{celebration}}.\nВ небе фейерверк! 🎉"));
        }

        [Test]
        public void ApplyNewYearPhrases_IncompleteMidnightPair_UsesBothDefaults()
        {
            var phrases = new Dictionary<string, string>(Phrases);
            phrases.Remove("celebrationAfterMidnight");

            var result = StoryComputations.ApplyNewYearPhrases("{{opening}} {{celebration}}", phrases,
                "UTC", DateTimeOffset.Parse("2027-01-01T00:00:00Z"));

            Assert.That(result, Is.EqualTo("Осталось несколько минут. Бьют часы!"));
        }

        [TestCase("Обычный текст.", "Обычный текст.")]
        [TestCase("{{opening}} Ты у ёлки. {{celebration}}🎉", "Ты у ёлки. 🎉")]
        public void ApplyNewYearPhrases_WithoutPayload_DoesNotExposeTokens(string text, string expected)
        {
            var result = StoryComputations.ApplyNewYearPhrases(text, null, "UTC", DateTimeOffset.Parse("2027-01-01T00:00:00Z"));

            Assert.That(result, Is.EqualTo(expected));
        }

        [TestCase("2026-12-31T20:59:59Z", "2026-12-31")]
        [TestCase("2026-12-31T21:00:00Z", "2027-01-01")]
        public void ToMoscowDate_UtcMoment_DateInMoscow(string utc, string expected)
        {
            var date = StoryComputations.ToMoscowDate(DateTimeOffset.Parse(utc));

            Assert.That(date, Is.EqualTo(DateTime.Parse(expected)));
        }
    }
}
