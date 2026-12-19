using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace ProtocolSmoke
{
    internal static class DeckChartEditRetryTests
    {
        internal static void Run(List<string> failures)
        {
            var retry = default(DeckChartEditRetry);
            for (int i = 0; i < DeckChartEditRetry.MaxAttempts; ++i)
            {
                if (retry.Next(i) != DeckChartEditRetry.Step.Send ||
                    retry.Next(i + 0.5f) != DeckChartEditRetry.Step.Wait)
                {
                    failures.Add("Unconfirmed deck-chart edits must retry with a bounded cadence.");
                    return;
                }
            }
            if (retry.Next(DeckChartEditRetry.MaxAttempts) != DeckChartEditRetry.Step.Expired ||
                retry.Next(40) != DeckChartEditRetry.Step.Expired)
                failures.Add("A silently refused chart edit holds later queue entries forever.");
            retry = default;
            if (retry.Next(40) != DeckChartEditRetry.Step.Send)
                failures.Add("The next edit did not get a fresh retry budget.");
            if (!DeckChartWire.HasUniqueMarkIds(new[] { new ChartMark { Id = 1 }, new ChartMark { Id = 2 } }) ||
                DeckChartWire.HasUniqueMarkIds(new[] { new ChartMark { Id = 1 }, new ChartMark { Id = 2 }, new ChartMark { Id = 1 } }))
                failures.Add("A chart snapshot with duplicate IDs must not replace the accepted document.");
        }
    }
}
