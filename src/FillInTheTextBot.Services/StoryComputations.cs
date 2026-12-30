using System;
using System.Collections.Generic;
using System.Globalization;
using FillInTheTextBot.Models;

namespace FillInTheTextBot.Services
{
    /// <summary>
    /// Встроенные вычислители значений для отдельных историй.
    /// Значения, известные до опроса, привязаны к ключу текста (textKey):
    /// когда бот собирается отрендерить такой текст, посчитанное значение кладётся в контекст Dialogflow
    /// и едет вместе с запросом рендера (без отдельного сетевого вызова), а в тексте подставляется через #context.
    /// Срабатывает при любом способе запуска истории (по названию, как «самая свежая», случайно и т.п.),
    /// потому что textKey — общий для всех точек входа.
    /// Если вычислитель вернул null или упал с исключением, контекст не создаётся — в Dialogflow срабатывает
    /// фоллбэк (у параметра пустой defaultValue и заданы prompts), и значение спрашивается у игрока.
    /// </summary>
    public static class StoryComputations
    {
        /// <summary>Московское смещение (UTC+3, без перехода на летнее время).</summary>
        private static readonly TimeSpan MoscowOffset = TimeSpan.FromHours(3);

        /// <summary>Ключ — textKey истории, значение — что и куда вычислять.</summary>
        private static readonly IReadOnlyDictionary<string, StoryComputationDefinition> Definitions =
            new Dictionary<string, StoryComputationDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                // Каникулы на пляже: «сколько дней до конца лета» вместо вопроса игроку.
                ["text-37-1"] = new()
                {
                    ContextName = "summer-days",
                    ParameterName = "daysLeft",
                    LifeSpan = 2,
                    Compute = SummerDaysLeft
                }
            };

        /// <summary>
        /// Строит контекст с вычисленным значением для указанного текста, используя текущую московскую дату.
        /// Возвращает false, если для текста нет вычислителя или значение неприменимо (тогда context = null).
        /// </summary>
        public static bool TryBuildContext(string textKey, out Context context)
        {
            return TryBuildContext(textKey, MoscowToday(), out context);
        }

        /// <summary>
        /// Перегрузка с явной датой — для тестов. Никогда не бросает исключений: любая ошибка вычисления
        /// логируется метрикой и приводит к false/null (то есть к фоллбэку с вопросом игроку).
        /// </summary>
        public static bool TryBuildContext(string textKey, DateTime today, out Context context)
        {
            context = null;

            if (string.IsNullOrEmpty(textKey) || !Definitions.TryGetValue(textKey, out var definition))
            {
                return false;
            }

            try
            {
                var value = definition.Compute(today);

                if (value == null)
                {
                    return false;
                }

                context = new Context
                {
                    Name = definition.ContextName,
                    LifeSpan = definition.LifeSpan,
                    Parameters = new Dictionary<string, string>
                    {
                        [definition.ParameterName] = value
                    }
                };

                return true;
            }
            catch (Exception)
            {
                // Вычисление не должно ломать ответ пользователю — деградируем до фоллбэка.
                MetricsCollector.Increment("computation_error", textKey);

                context = null;

                return false;
            }
        }

        // Опрос может закончиться уже после полуночи. Выбираем обе фразы при выдаче готовой истории.
        public static string ApplyNewYearPhrases(string text, IReadOnlyDictionary<string, string> phrases,
            string timeZoneId, DateTimeOffset now)
        {
            const string openingToken = "{{opening}}";
            const string celebrationToken = "{{celebration}}";

            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            // Ответы игрока находятся между этими двумя метками. Их содержимое не меняем.
            var start = text.IndexOf(openingToken, StringComparison.Ordinal);
            var end = text.LastIndexOf(celebrationToken, StringComparison.Ordinal);
            if (start < 0 || end < start + openingToken.Length)
            {
                return text;
            }

            var opening = phrases?.GetValueOrDefault("opening");
            var celebration = phrases?.GetValueOrDefault("celebration");

            if (!string.IsNullOrWhiteSpace(timeZoneId) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var zone))
            {
                var local = TimeZoneInfo.ConvertTime(now, zone);
                if (local.Month == 12 && local.Day == 31)
                {
                    var minutes = (24 - local.Hour) * 60 - local.Minute;
                    var countdown = phrases?.GetValueOrDefault("countdown");
                    if (!string.IsNullOrWhiteSpace(countdown))
                    {
                        opening = countdown.Replace("{{minutes}}", FormatMinutes(minutes));
                    }
                }
                // Новогодняя ротация продолжается до 7 января включительно.
                else if (local.Month == 1 && local.Day <= 7)
                {
                    var afterOpening = phrases?.GetValueOrDefault("openingAfterMidnight");
                    var afterCelebration = phrases?.GetValueOrDefault("celebrationAfterMidnight");
                    if (!string.IsNullOrWhiteSpace(afterOpening) && !string.IsNullOrWhiteSpace(afterCelebration))
                    {
                        opening = afterOpening;
                        celebration = afterCelebration;
                    }
                }
            }

            return (text[..start] + opening + text[(start + openingToken.Length)..end]
                + celebration + text[(end + celebrationToken.Length)..]).Trim();
        }

        private static string FormatMinutes(int minutes)
        {
            var unit = (minutes % 100) switch
            {
                11 or 12 or 13 or 14 => "минут",
                _ when minutes % 10 == 1 => "минута",
                _ when minutes % 10 is 2 or 3 or 4 => "минуты",
                _ => "минут"
            };

            return $"{minutes} {unit}";
        }

        /// <summary>Текущая дата по Москве (UTC+3).</summary>
        public static DateTime MoscowToday()
        {
            return ToMoscowDate(DateTimeOffset.UtcNow);
        }

        public static DateTime ToMoscowDate(DateTimeOffset moment)
        {
            return moment.ToOffset(MoscowOffset).Date;
        }

        /// <summary>
        /// Сколько дней осталось до конца лета (30 августа) от указанной даты.
        /// Считается только в пределах сезона — с 29 мая по 29 августа. Вне этого окна
        /// (в том числе зимой и осенью) возвращает null, и значение спрашивается у игрока.
        /// </summary>
        private static string SummerDaysLeft(DateTime today)
        {
            var date = today.Date;

            var seasonStart = new DateTime(date.Year, 5, 29);
            var endOfSummer = new DateTime(date.Year, 8, 30);

            var daysLeft = (endOfSummer - date).Days;

            if (date < seasonStart || daysLeft < 1)
            {
                return null;
            }

            return daysLeft.ToString(CultureInfo.InvariantCulture);
        }
    }
}
