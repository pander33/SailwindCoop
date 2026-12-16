using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        internal static bool TraderFleetReady { get; private set; }

        private static class LogicalFleet
        {
            internal static FieldInfo State, Fleet, Traffic, Books, NextBook, Ready, Loading, Id;
            internal static FieldInfo[] Boat, Report, Book;
            internal static ConstructorInfo NewBoat, NewReport, NewBook, NewReportList, NewBoatList, NewBookList;
            internal static MethodInfo BlocksGameplay, KnownGroup, Clocked;
            internal static Guid Writer, Viewer, Classic;
            internal static ulong Published, Viewed;
            internal static EoTraderFleetMsg Seed, LatestClassic;
            internal static EoTraderFleetState View;
            internal static object AppliedSeedTo, AppliedViewTo;
            internal static bool ViewPending, WasAuthority;
            internal static float NextPublish, NextQuery;

            internal static bool Bind()
            {
                var boat = T("BoatState"); var report = T("ReportState"); var book = T("BookSnapshot");
                if (_assembly.GetName().Version != new Version(1, 2, 4, 0) || boat == null || report == null || book == null ||
                    Sha256File(typeof(EconomyUI).Assembly.Location) != WorldServer.CargoPriceGridProvider.GameAssemblyDigest ||
                    !TryEconomyOverhaulFingerprint(out string digest, out _) ||
                    !string.Equals(digest, WorldServer.CargoPriceGridProvider.ReleasedEoDigest, StringComparison.Ordinal)) return false;
                State = Field("World", "State"); Ready = Field("World", "Ready"); Loading = Field("World", "Loading");
                Fleet = Field("SaveState", "fleet"); Traffic = Field("SaveState", "trafficTime");
                Books = Field("SaveState", "bookSnapshots"); NextBook = Field("SaveState", "bookNextId");
                if (State?.IsStatic != true || State.FieldType != T("SaveState") || Ready?.IsStatic != true ||
                    Ready.FieldType != typeof(bool) || Loading?.IsStatic != true || Loading.FieldType != typeof(bool) ||
                    Fleet?.FieldType != typeof(List<>).MakeGenericType(boat) || Traffic?.FieldType != typeof(double) ||
                    Books?.FieldType != typeof(List<>).MakeGenericType(book) || NextBook?.FieldType != typeof(int))
                    return false;
                var reportList = typeof(List<>).MakeGenericType(report);
                Boat = Shape(boat,
                    F("id", typeof(int)), F("home", typeof(int)), F("origin", typeof(int)), F("destination", typeof(int)),
                    F("group", typeof(string)), F("units", typeof(int)), F("weight", typeof(int)), F("speed", typeof(float)),
                    F("wait", typeof(float)), F("remaining", typeof(double)), F("trip", typeof(double)),
                    F("network", typeof(int[])), F("goods", typeof(int[])), F("reports", reportList), F("book", typeof(List<int>)),
                    F("knownEvents", typeof(List<int>)), F("lane", typeof(int)), F("reportIds", typeof(int[])));
                Report = Shape(report, F("port", typeof(int)), F("day", typeof(int)), F("approved", typeof(bool)),
                    F("cap", typeof(float)), F("supply", typeof(float[])), F("values", typeof(float[])),
                    F("buy", typeof(int[])), F("sell", typeof(int[])), F("surplus", typeof(float)), F("deficit", typeof(float)));
                Book = Shape(book, F("id", typeof(int)), F("port", typeof(int)), F("day", typeof(int)), F("seen", typeof(double)),
                    F("buy", typeof(int[])), F("sell", typeof(int[])));
                if (Boat == null || Report == null || Book == null) return false;
                Id = Boat[0];
                NewBoat = boat.GetConstructor(Type.EmptyTypes); NewReport = report.GetConstructor(Type.EmptyTypes);
                NewBook = book.GetConstructor(Type.EmptyTypes); NewBoatList = Fleet.FieldType.GetConstructor(Type.EmptyTypes);
                NewBookList = Books.FieldType.GetConstructor(Type.EmptyTypes); NewReportList = reportList.GetConstructor(Type.EmptyTypes);
                BlocksGameplay = AccessTools.PropertyGetter(T("Startup"), "BlocksGameplay");
                KnownGroup = AccessTools.DeclaredMethod(T("FleetDefinitions"), "KnownGroup", new[] { typeof(string) });
                return NewBoat != null && NewReport != null && NewBook != null && NewBoatList != null && NewBookList != null &&
                    NewReportList != null && BlocksGameplay?.IsStatic == true && BlocksGameplay.ReturnType == typeof(bool) &&
                    KnownGroup?.IsStatic == true && KnownGroup.ReturnType == typeof(bool);
            }

            private readonly struct NativeField
            {
                internal readonly string Name;
                internal readonly Type Type;
                internal NativeField(string name, Type type) { Name = name; Type = type; }
            }
            private static NativeField F(string name, Type type) => new NativeField(name, type);
            private static FieldInfo[] Shape(Type t, params NativeField[] fields)
            {
                var result = new FieldInfo[fields.Length];
                for (int i = 0; i < fields.Length; i++)
                {
                    var field = AccessTools.DeclaredField(t, fields[i].Name);
                    if (field == null || field.IsStatic || field.FieldType != fields[i].Type) return null;
                    result[i] = field;
                }
                return result;
            }

            internal static object ReadyWorld() =>
                GameState.playing && !GameState.currentlyLoading && (bool)Ready.GetValue(null) &&
                !(bool)Loading.GetValue(null) && !(bool)BlocksGameplay.Invoke(null, null)
                    ? State.GetValue(null) : null;

            private static TVal Get<TVal>(FieldInfo[] fields, object obj, int index) => (TVal)fields[index].GetValue(obj);
            private static int[] Copy(int[] value) => value == null ? null : (int[])value.Clone();
            private static float[] Copy(float[] value) => value == null ? null : (float[])value.Clone();
            private static int[] IntList(object value) => value is List<int> list ? list.ToArray() : null;

            internal static EoTraderFleetState Capture(object world)
            {
                if (!(Fleet.GetValue(world) is IList nativeFleet) || !(Books.GetValue(world) is IList nativeBooks) ||
                    nativeFleet.Count > EoTraderFleetState.MaxBoats || nativeBooks.Count > EoTraderFleetState.MaxBooks)
                    throw new InvalidOperationException("Native NPC fleet is unavailable or exceeds its verified layout.");
                var result = new EoTraderFleetState
                {
                    TrafficTime = (double)Traffic.GetValue(world), NextBook = (int)NextBook.GetValue(world),
                    Boats = new EoTraderFleetState.Boat[nativeFleet.Count], Books = new EoTraderFleetState.Book[nativeBooks.Count]
                };
                var table = new List<EoTraderFleetState.Report>();
                var index = new Dictionary<object, int>();
                for (int i = 0; i < nativeFleet.Count; i++)
                {
                    var row = nativeFleet[i];
                    var reports = new List<int>();
                    if (Boat[13].GetValue(row) is IList from)
                        foreach (var report in from)
                        {
                            if (report == null) continue;
                            if (!index.TryGetValue(report, out int key))
                            {
                                key = table.Count;
                                if (key >= EoTraderFleetState.MaxReports) throw new InvalidOperationException("Native report table is too large.");
                                index.Add(report, key);
                                table.Add(new EoTraderFleetState.Report
                                {
                                    Port = Get<int>(Report, report, 0), Day = Get<int>(Report, report, 1),
                                    Approved = Get<bool>(Report, report, 2), Cap = Get<float>(Report, report, 3),
                                    Supply = Copy(Get<float[]>(Report, report, 4)), Values = Copy(Get<float[]>(Report, report, 5)),
                                    Buy = Copy(Get<int[]>(Report, report, 6)), Sell = Copy(Get<int[]>(Report, report, 7)),
                                    Surplus = Get<float>(Report, report, 8), Deficit = Get<float>(Report, report, 9)
                                });
                            }
                            reports.Add(key);
                        }
                    result.Boats[i] = new EoTraderFleetState.Boat
                    {
                        Id = Get<int>(Boat, row, 0), Home = Get<int>(Boat, row, 1), Origin = Get<int>(Boat, row, 2),
                        Destination = Get<int>(Boat, row, 3), Group = Get<string>(Boat, row, 4), Units = Get<int>(Boat, row, 5),
                        Weight = Get<int>(Boat, row, 6), Speed = Get<float>(Boat, row, 7), Wait = Get<float>(Boat, row, 8),
                        Remaining = Get<double>(Boat, row, 9), Trip = Get<double>(Boat, row, 10),
                        Network = Copy(Get<int[]>(Boat, row, 11)), Goods = Copy(Get<int[]>(Boat, row, 12)),
                        Reports = reports.ToArray(), Books = IntList(Boat[14].GetValue(row)), Known = IntList(Boat[15].GetValue(row)),
                        Lane = Get<int>(Boat, row, 16)
                    };
                }
                result.Reports = table.ToArray();
                for (int i = 0; i < nativeBooks.Count; i++)
                {
                    var row = nativeBooks[i];
                    result.Books[i] = new EoTraderFleetState.Book
                    {
                        Id = Get<int>(Book, row, 0), Port = Get<int>(Book, row, 1), Day = Get<int>(Book, row, 2),
                        Seen = Get<double>(Book, row, 3), Buy = Copy(Get<int[]>(Book, row, 4)), Sell = Copy(Get<int[]>(Book, row, 5))
                    };
                }
                return result;
            }

            private static void Put(FieldInfo[] shape, object target, params object[] values)
            {
                for (int i = 0; i < shape.Length; i++) shape[i].SetValue(target, values[i]);
            }

            private static bool SameLeg(object live, EoTraderFleetState.Boat row) =>
                Get<string>(Boat, live, 4) == row.Group && Get<int>(Boat, live, 1) == row.Home &&
                Get<int>(Boat, live, 2) == row.Origin && Get<int>(Boat, live, 3) == row.Destination &&
                Get<int>(Boat, live, 16) == row.Lane;

            internal static void Apply(object world, EoTraderFleetState incoming)
            {
                var reports = new object[incoming.Reports.Length];
                for (int i = 0; i < reports.Length; i++)
                {
                    var row = incoming.Reports[i];
                    var native = reports[i] = NewReport.Invoke(null);
                    Put(Report, native, row.Port, row.Day, row.Approved, row.Cap, Copy(row.Supply), Copy(row.Values),
                        Copy(row.Buy), Copy(row.Sell), row.Surplus, row.Deficit);
                }
                var books = (IList)NewBookList.Invoke(null);
                foreach (var row in incoming.Books)
                {
                    var native = NewBook.Invoke(null);
                    Put(Book, native, row.Id, row.Port, row.Day, row.Seen, Copy(row.Buy), Copy(row.Sell));
                    books.Add(native);
                }

                var old = Fleet.GetValue(world) as IList;
                var indexed = new Dictionary<int, object>();
                if (old != null)
                    foreach (var live in old)
                        if (live != null) indexed[Get<int>(Boat, live, 0)] = live;
                var newFleet = (IList)NewBoatList.Invoke(null);
                bool sameMembership = old != null && old.Count == incoming.Boats.Length;
                var reused = new HashSet<int>();
                // Validate and allocate native schema before modifying existing world objects.
                foreach (var row in incoming.Boats)
                {
                    if (!(bool)KnownGroup.Invoke(null, new object[] { row.Group }))
                        throw new InvalidOperationException("Unrecognized native NPC trader group.");
                    if (indexed.TryGetValue(row.Id, out var live) && SameLeg(live, row))
                    {
                        reused.Add(row.Id);
                        newFleet.Add(live);
                    }
                    else newFleet.Add(NewBoat.Invoke(null));
                    if (sameMembership && !ReferenceEquals(old[newFleet.Count - 1], newFleet[newFleet.Count - 1]))
                        sameMembership = false;
                }

                for (int i = 0; i < incoming.Boats.Length; i++)
                {
                    var row = incoming.Boats[i];
                    var reportList = (IList)NewReportList.Invoke(null);
                    for (int j = 0; j < row.Reports.Length; j++) reportList.Add(reports[row.Reports[j]]);
                    Put(Boat, newFleet[i], row.Id, row.Home, row.Origin, row.Destination, row.Group, row.Units,
                        row.Weight, row.Speed, row.Wait, row.Remaining, row.Trip, Copy(row.Network), Copy(row.Goods),
                        reportList, row.Books == null ? null : new List<int>(row.Books),
                        row.Known == null ? null : new List<int>(row.Known), row.Lane, null);
                }

                // Preserve unaffected native trader instances, but not a copy whose itinerary/rig changed.
                // Native VisibleTraders.Scan/Begin chooses real hulls for this client's own local observer.
                StopMirroring();
                if (TraderView.Shown.GetValue(null) is IDictionary shown)
                {
                    TraderView.Retire.Clear();
                    foreach (DictionaryEntry item in shown)
                        if (item.Key is int id && EoTraderVisualMsg.RegularId(id) && !reused.Contains(id))
                            TraderView.Retire.Add(item.Value);
                    foreach (var visual in TraderView.Retire)
                        if (visual != null) TraderView.Release.Invoke(null, new[] { visual });
                    TraderView.Retire.Clear();
                }
                if (!sameMembership) Fleet.SetValue(world, newFleet);
                Traffic.SetValue(world, incoming.TrafficTime);
                NextBook.SetValue(world, incoming.NextBook);
                Books.SetValue(world, books);
                if (!sameMembership) TraderView.NextScan.SetValue(null, 0f);
            }
        }

        private static bool LogicalDedicated(CoopNet net) => SessionGateway.IsDedicatedPlaying &&
            SessionGateway.HasRemoteModFeature(net, EoTraderFleetMsg.Feature | ModFeatures.EoMarketContinuation124) &&
            CoopBehaviour.Instance?.Dedicated?.SupportsCargoPriceGrid != true;

        internal static bool AwaitingFleetSeed(CoopNet net) => TraderFleetReady && LogicalDedicated(net) &&
            SessionGateway.IsEconomyAuthority(net) && (LogicalFleet.Writer == System.Guid.Empty ||
            !ReferenceEquals(LogicalFleet.AppliedSeedTo, LogicalFleet.State.GetValue(null)));

        internal static bool TryPairTraderFleet(CoopNet net, EconomyStateMsg observation)
        {
            if (!LogicalDedicated(net)) return true;
            if (!TraderFleetReady || !SessionGateway.IsEconomyAuthority(net) || AwaitingFleetSeed(net) ||
                observation.NativeContinuation == null || MarketSync.Instance?.PauseNativeMarketProgress != false) return false;
            try
            {
                var world = LogicalFleet.ReadyWorld();
                if (world == null || !ReferenceEquals(world, LogicalFleet.AppliedSeedTo)) return false;
                observation.NativeFleet = new EoTraderFleetMsg
                {
                    Stage = EoTraderFleetMsg.Phase.Publish, Lease = LogicalFleet.Writer,
                    Sequence = ++LogicalFleet.Published, Data = LogicalFleet.Capture(world).Encode()
                };
                return true;
            }
            catch (Exception ex) { Fault("logical trader fleet checkpoint", ex); return false; }
        }

        // Fleet.Tick settles trades; never let a follower settle a projected route.
        // EO also drives visual travel/berth phases through Clocked inside that tick.
        // Run only that helper for the local visible NPCs, restoring its one logical write.
        private static bool BeforeLogicalFleetTick(double __0)
        {
            if (!TraderFleetReady) return true;
            var net = CoopBehaviour.Instance?.Net;
            if (!SessionGateway.IsGameplayConnected(net)) return true;
            if (LogicalDedicated(net))
            {
                if (SessionGateway.IsEconomyAuthority(net))
                    return !AwaitingFleetSeed(net) && MarketSync.Instance?.PauseNativeMarketProgress == false;
            }
            else if (SessionGateway.IsP2PHost(net) || SessionGateway.IsDedicatedActive ||
                !SessionGateway.HasRemoteModFeature(net, EoTraderFleetMsg.Feature)) return true;
            try
            {
                if (LogicalFleet.AppliedViewTo == null ||
                    !ReferenceEquals(LogicalFleet.AppliedViewTo, LogicalFleet.State.GetValue(null)) ||
                    !(TraderView.Shown.GetValue(null) is IDictionary shown)) return false;
                var remaining = LogicalFleet.Boat[9];
                foreach (DictionaryEntry item in shown)
                {
                    if (!(item.Key is int id) || !EoTraderVisualMsg.RegularId(id) || item.Value == null) continue;
                    var boat = TraderView.Boat.GetValue(item.Value);
                    if (boat == null) continue;
                    object before = remaining.GetValue(boat);
                    try { LogicalFleet.Clocked.Invoke(null, new object[] { boat, __0 }); }
                    finally { remaining.SetValue(boat, before); }
                }
            }
            catch (Exception ex) { Fault("logical trader visual clock", ex); }
            return false;
        }

        private static void ApplyTraderFleet(Harmony harmony, ref int ok, ref int total)
        {
            try
            {
                if (!TraderVisualsReady || !LogicalFleet.Bind()) return;
                LogicalFleet.Clocked = AccessTools.DeclaredMethod(T("VisibleTraders"), "Clocked",
                    new[] { T("BoatState"), typeof(double) });
                if (LogicalFleet.Clocked?.IsStatic != true || LogicalFleet.Clocked.ReturnType != typeof(bool)) return;
                total++;
                bool tick = Patch(harmony, "Fleet", "Tick", prefix: nameof(BeforeLogicalFleetTick));
                if (tick) ok++;
                TraderFleetReady = tick;
            }
            catch (Exception ex) { Fault("logical trader fleet binding", ex); }
        }

        internal static void ReceiveTraderFleet(CoopNet net, EoTraderFleetMsg msg, NetPeer fromPeer)
        {
            if (!TraderFleetReady || !SessionGateway.CanReceiveModState(net) || SessionGateway.IsReceivingUnreliable(net) ||
                !SessionGateway.HasRemoteModFeature(net, EoTraderFleetMsg.Feature) ||
                !SessionGateway.IsFromServerOrHost(net, fromPeer) || SessionGateway.IsDedicatedActive &&
                (!SessionGateway.IsServerPushInDedicated(net, fromPeer) || CoopBehaviour.Instance?.Dedicated?.SupportsCargoPriceGrid == true))
                return;
            try
            {
                if (msg.Stage == EoTraderFleetMsg.Phase.Seed && SessionGateway.IsDedicatedActive)
                {
                    if (msg.Lease != LogicalFleet.Writer && msg.Lease != LogicalFleet.Seed?.Lease)
                        LogicalFleet.Seed = msg;
                    return;
                }
                if (msg.Stage != EoTraderFleetMsg.Phase.View || SessionGateway.IsP2PHost(net) ||
                    (msg.Lease == LogicalFleet.Viewer && msg.Sequence <= LogicalFleet.Viewed)) return;
                var snapshot = EoTraderFleetState.Decode(msg.Data);
                LogicalFleet.View = snapshot;
                LogicalFleet.Viewer = msg.Lease;
                LogicalFleet.Viewed = msg.Sequence;
                LogicalFleet.ViewPending = true;
            }
            catch (Exception ex) { Fault("logical trader fleet receipt", ex); }
        }

        internal static void TickTraderFleet(CoopNet net)
        {
            if (!TraderFleetReady || !SessionGateway.IsGameplayConnected(net)) return;
            try
            {
                bool dedicated = LogicalDedicated(net);
                bool authority = dedicated && SessionGateway.IsEconomyAuthority(net);
                if (!authority && LogicalFleet.WasAuthority)
                {
                    LogicalFleet.Writer = System.Guid.Empty;
                    LogicalFleet.AppliedSeedTo = null;
                    LogicalFleet.Seed = null;
                }
                LogicalFleet.WasAuthority = authority;
                if (dedicated && Time.unscaledTime >= LogicalFleet.NextQuery &&
                    (authority ? LogicalFleet.Writer == System.Guid.Empty : LogicalFleet.View == null))
                {
                    LogicalFleet.NextQuery = Time.unscaledTime + 2f;
                    SessionGateway.SendMod(net, new EoTraderFleetMsg(), EoTraderFleetMsg.Feature);
                }
                var world = LogicalFleet.ReadyWorld();
                if (world == null) return;
                if (authority && LogicalFleet.Seed != null && LogicalFleet.Seed.Lease != LogicalFleet.Writer)
                {
                    var seed = LogicalFleet.Seed;
                    if (seed.Data.Length != 0) LogicalFleet.Apply(world, EoTraderFleetState.Decode(seed.Data));
                    LogicalFleet.AppliedSeedTo = world;
                    LogicalFleet.Writer = seed.Lease;
                    // Keep the offer sequence monotone across a reload under the same lease.
                    LogicalFleet.View = null;
                    LogicalFleet.AppliedViewTo = null;
                }
                if (authority && LogicalFleet.Writer != System.Guid.Empty && !ReferenceEquals(LogicalFleet.AppliedSeedTo, world))
                {
                    // Same connection but game state reloaded: require a fresh current seed, not this client's disk copy.
                    LogicalFleet.Writer = System.Guid.Empty;
                    LogicalFleet.Seed = null;
                    LogicalFleet.NextQuery = 0;
                    return;
                }

                if (!SessionGateway.IsEconomyAuthority(net) && LogicalFleet.View != null &&
                    (LogicalFleet.ViewPending || !ReferenceEquals(LogicalFleet.AppliedViewTo, world)))
                {
                    LogicalFleet.Apply(world, LogicalFleet.View);
                    LogicalFleet.AppliedViewTo = world;
                    LogicalFleet.ViewPending = false;
                }

                bool classic = SessionGateway.IsP2PHost(net) && SessionGateway.HasAnyModPeer(net, EoTraderFleetMsg.Feature);
                if (!classic || Time.unscaledTime < LogicalFleet.NextPublish) return;
                LogicalFleet.NextPublish = Time.unscaledTime + 2.5f;
                var data = LogicalFleet.Capture(world).Encode();
                if (LogicalFleet.Classic == System.Guid.Empty) LogicalFleet.Classic = System.Guid.NewGuid();
                var msg = new EoTraderFleetMsg
                {
                    Stage = EoTraderFleetMsg.Phase.View, Lease = LogicalFleet.Classic,
                    Sequence = ++LogicalFleet.Published, Data = data
                };
                LogicalFleet.LatestClassic = msg;
                SessionGateway.SendMod(net, msg, EoTraderFleetMsg.Feature);
            }
            catch (Exception ex)
            {
                LogicalFleet.NextPublish = Time.unscaledTime + 2.5f;
                Fault("logical trader fleet update", ex);
            }
        }

        internal static void SendTraderFleetBaseline(CoopNet net, NetPeer peer)
        {
            if (LogicalFleet.LatestClassic != null && SessionGateway.IsP2PHost(net) &&
                SessionGateway.HasPeerModFeature(net, peer, EoTraderFleetMsg.Feature))
                SessionGateway.ReplyMod(net, peer, LogicalFleet.LatestClassic);
        }

        private static bool FleetOwnsTraderVisuals(CoopNet net) => TraderFleetReady &&
            LogicalFleet.AppliedViewTo != null && !SessionGateway.IsEconomyAuthority(net);

        private static void ClearTraderFleet()
        {
            LogicalFleet.Seed = LogicalFleet.LatestClassic = null;
            LogicalFleet.View = null;
            LogicalFleet.Writer = LogicalFleet.Viewer = LogicalFleet.Classic = System.Guid.Empty;
            LogicalFleet.Published = LogicalFleet.Viewed = 0;
            LogicalFleet.AppliedSeedTo = LogicalFleet.AppliedViewTo = null;
            LogicalFleet.ViewPending = LogicalFleet.WasAuthority = false;
            LogicalFleet.NextPublish = LogicalFleet.NextQuery = 0;
        }
    }
}
