using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace FillInTheTextBot.Services.Rotation
{
    public sealed record RotationSnapshot(StoryCatalog Catalog, RotationRules Rules, RotationSources Sources)
    {
        internal (string TextKey, DateTime From, DateTime To, bool IsYearly)? WelcomeCampaign { get; private set; }

        public static bool TryCreate(RotationSources sources, out RotationSnapshot snapshot, out IReadOnlyList<string> errors)
        {
            snapshot = null;

            var catalog = StoryCatalog.FromFileNames(sources.StoryFiles ?? []);

            if (catalog.Numbers.Count == 0)
            {
                errors = ["Не найдено ни одной истории"];

                return false;
            }

            RotationRules rules;

            try
            {
                rules = sources.RulesJson is null ? RotationRules.Empty : RotationRules.Parse(sources.RulesJson);
            }
            catch (JsonException e)
            {
                errors = [e.Message];

                return false;
            }

            errors = rules.Validate(catalog);

            if (errors.Count > 0)
            {
                return false;
            }

            snapshot = new RotationSnapshot(catalog, rules, sources);
            var welcome = rules.Campaigns.FirstOrDefault(campaign => campaign.Welcome);
            if (welcome is not null)
            {
                RotationCampaign.TryParseDate(welcome.From, out var from, out var isYearly);
                RotationCampaign.TryParseDate(welcome.To, out var to, out _);
                snapshot.WelcomeCampaign = (welcome.Texts[0], from, to, isYearly);
            }

            return true;
        }
    }
}
