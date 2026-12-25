using System;
using System.Collections.Generic;
using System.Linq;

namespace SailwindCoop.Sync
{
    // Only the owner's locally loaded slot supplies these fields; the server's item/economy record wins everywhere else.
    internal static class OwnerPersonalOverlay
    {
        internal static bool HasContent(LoggedMission[] rows) => rows?.Any(r => r != null && r.goodIndex != 0) == true;
        internal static bool HasContent(TradeReceipt[] rows) => rows?.Any(r => r != null && (r.day >= 0 || !string.IsNullOrEmpty(r.portName))) == true;
        internal static bool HasContent(int[] values) => values?.Any(n => n != 0) == true;
        internal static bool HasContent(DaySheet[] rows) =>
            rows?.Any(r => r != null && (r.day != 0 || HasContent(r.profits) || HasContent(r.expenses))) == true;
        internal static bool HasContent(DaySheet[][] rows) => rows?.Any(HasContent) == true;
        internal static bool HasContent(PriceReport[] rows) =>
            rows?.Any(r => r != null && (HasContent(r.buyPrices) || HasContent(r.sellPrices))) == true;
        internal static bool HasContent(ChartData c) => c != null && (c.tempLine != null ||
            c.lines?.Any(l => l != null) == true || c.points?.Any(p => p != null) == true);

        private static int[] Copy(int[] v, int minimum = 0)
        {
            if (v == null && minimum == 0) return null;
            var copy = new int[Math.Max(minimum, v?.Length ?? 0)];
            if (v != null) Array.Copy(v, copy, v.Length);
            return copy;
        }

        internal static LoggedMission[] Copy(LoggedMission[] src)
        {
            var result = new LoggedMission[Math.Max(10, src?.Length ?? 0)];
            for (int i = 0; i < result.Length; i++)
            {
                var r = i < (src?.Length ?? 0) ? src[i] : null;
                result[i] = r == null ? new LoggedMission() : new LoggedMission { day = r.day, goodIndex = r.goodIndex,
                    destinationName = r.destinationName, deliveredGoodCount = r.deliveredGoodCount,
                    totalReward = r.totalReward, totalRep = r.totalRep, repRegion = r.repRegion };
            }
            return result;
        }

        internal static TradeReceipt[] Copy(TradeReceipt[] src)
        {
            var result = new TradeReceipt[Math.Max(12, src?.Length ?? 0)];
            for (int i = 0; i < (src?.Length ?? 0); i++)
            {
                var r = src[i];
                if (r == null) continue;
                // Native ShowReceipt iterates goods.Length and indexes each companion at i.
                // Keep longer companion data as-is; empty entries use the native zero value.
                int width = Math.Max(12, r.goods?.Length ?? 0);
                result[i] = new TradeReceipt { day = r.day, portName = r.portName,
                    goods = Copy(r.goods, width), tradeAmounts = Copy(r.tradeAmounts, width),
                    tradeTotals = Copy(r.tradeTotals, width), tradeCurrencies = Copy(r.tradeCurrencies, width) };
            }
            return result;
        }

        internal static PriceReport[] Copy(PriceReport[] src)
        {
            if (src == null) return null;
            // LoadGame's 1.0.6 contract is 34 ports/65 goods; it ignores the resized
            // outer array returned by ResizeArray. Keep missing ports null and missing
            // goods at native zero (unknown), without fabricating a price report.
            var result = new PriceReport[Math.Max(34, src.Length)];
            for (int i = 0; i < src.Length; i++)
            {
                var r = src[i];
                if (r != null) result[i] = new PriceReport { day = r.day, approved = r.approved,
                    buyPrices = Copy(r.buyPrices, 65), sellPrices = Copy(r.sellPrices, 65) };
            }
            return result;
        }

        // The legacy dayLogs field is no longer a live journal. Keep its exact shape and data.
        internal static DaySheet[] CopyLegacy(DaySheet[] src) => src?.Select(r => r == null ? null :
            new DaySheet { day = r.day, profits = Copy(r.profits), expenses = Copy(r.expenses) }).ToArray();

        internal static DaySheet[][] Copy(DaySheet[][] src)
        {
            if (src == null) return null;
            // Native LoadGame accesses four currencies. DayLog.LoadData indexes 20 days and the all-time sheet;
            // the next expense also writes to both the current day and the all-time sheet.
            var result = new DaySheet[Math.Max(4, src.Length)][];
            int categories = Enum.GetNames(typeof(TransactionCategory)).Length;
            for (int i = 0; i < result.Length; i++)
            {
                var rows = i < src.Length ? src[i] : null;
                var copy = new DaySheet[Math.Max(21, rows?.Length ?? 0)];
                for (int j = 0; j < copy.Length; j++)
                {
                    var r = j < (rows?.Length ?? 0) ? rows[j] : null;
                    if (r != null) copy[j] = new DaySheet { day = r.day, profits = Copy(r.profits, categories),
                        expenses = Copy(r.expenses, categories) };
                    else if (j == 0 || j == 20) copy[j] = new DaySheet();
                }
                result[i] = copy;
            }
            return result;
        }

        private static ChartLine CopyLine(ChartLine l) => l == null ? null :
            new ChartLine { startX = l.startX, startY = l.startY, endX = l.endX, endY = l.endY, color = l.color };

        internal static ChartData CopyChart(ChartData c) => c == null ? null : new ChartData {
            tempLine = CopyLine(c.tempLine), lines = c.lines?.Select(CopyLine).ToList() ?? new List<ChartLine>(),
            points = c.points?.Select(p => p == null ? null : new ChartPoint { posX = p.posX, posY = p.posY }).ToList() ?? new List<ChartPoint>() };

        // The size comes from a successfully read native array (or the current destination), never a guessed constant.
        internal static int[] CopyQuests(int[] src, int[] existing, int nativeLength = 0)
        {
            if (src == null || src.Length == 0) return existing;
            return Copy(src, Math.Max(nativeLength, existing?.Length ?? 0));
        }

        internal static void CopyDiskFields(SaveContainer dst, SaveContainer src)
        {
            if (src.loggedMissions != null) dst.loggedMissions = Copy(src.loggedMissions);
            if (src.tradeReceipts != null) dst.tradeReceipts = Copy(src.tradeReceipts);
            if (src.quests != null) dst.quests = CopyQuests(src.quests, dst.quests);
            if (src.playerKnownPrices != null) dst.playerKnownPrices = Copy(src.playerKnownPrices);
            if (src.currencyDayLogs != null) dst.currencyDayLogs = Copy(src.currencyDayLogs);
            if (src.dayLogs != null) dst.dayLogs = CopyLegacy(src.dayLogs);
        }

        // T08 must not unload a locally marked chart that the cold dedicated
        // loader intentionally omits. Deferred native container/cart items are
        // reconstructed from ItemRecord (which has no ChartData); T06 only
        // restores charts in the synthesized native SavePrefabData list.
        internal static void RequireColdHostChartConservation(SaveContainer source)
        {
            if (source?.savedPrefabs == null) return;
            var marked = source.savedPrefabs.Where(p => p != null && HasContent(p.chartData)).ToArray();
            if (marked.Length == 0) return;
            var ids = source.savedPrefabs.Where(p => p != null).ToLookup(p => p.instanceId);
            foreach (var chart in marked)
            {
                if (chart.crateId > 0 || chart.inventorySlot >= 100)
                    throw new System.IO.InvalidDataException(
                        "Remove marked charts from crates and cargo carts before hosting to keep your chart marks.");
                if (chart.instanceId <= 0 || ids[chart.instanceId].Count() != 1)
                    throw new System.IO.InvalidDataException(
                        "A marked chart has no unique saved item identity. Your chart marks cannot be safely transferred.");
            }
        }

        internal static void CopyDiskCharts(SaveContainer dst, SaveContainer src)
        {
            if (dst.savedPrefabs == null || src.savedPrefabs == null) return;
            var charts = new Dictionary<long, ChartData>();
            long Key(SavePrefabData p) => (long)p.instanceId << 32 | (uint)p.prefabIndex;
            foreach (var s in src.savedPrefabs)
                if (s != null && s.instanceId > 0 && s.chartData != null) charts[Key(s)] = s.chartData;
            foreach (var p in dst.savedPrefabs)
                if (p != null && p.instanceId > 0 && charts.TryGetValue(Key(p), out var chart))
                    p.chartData = CopyChart(chart);
        }

        internal static void Apply(SaveContainer hosted, SaveContainer source)
        {
            if (hosted == null || source == null) return;
            CopyDiskFields(hosted, source);
            CopyDiskCharts(hosted, source);
        }
    }
}