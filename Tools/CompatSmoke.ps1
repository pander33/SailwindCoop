# Exercises production market/finance sync logic with an in-memory game and transport.
# Unity physics and EO's own Harmony patches still require in-game acceptance.
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$stub = @'
using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.Runtime;
using UnityEngine;
namespace UnityEngine {
 public static class Time { public static float unscaledTime, time, realtimeSinceStartup; }
 public static class Object {
  public static ShopArea[] Areas=Array.Empty<ShopArea>();
  public static T[] FindObjectsOfType<T>()=>Areas.OfType<T>().ToArray();
  public static void Destroy(object item) { ((ShipItem)item).Destroyed=true; }
 }
 public struct Vector3 { public float x,y,z; public static Vector3 zero=>default; public static float Distance(Vector3 a,Vector3 b)=>(float)Math.Sqrt((a-b).sqrMagnitude); public float sqrMagnitude => x*x+y*y+z*z; public static Vector3 operator -(Vector3 a, Vector3 b) => new Vector3 { x=a.x-b.x, y=a.y-b.y, z=a.z-b.z }; }
 public struct Quaternion { public static float Angle(Quaternion a, Quaternion b) => 0f; }
 public class Collider { public ShipItem Item; public T GetComponent<T>() where T:class=>Item as T; }
 public class Transform {
  public Transform parent; public Vector3 position; public ShopItemSpawner Spawner;
  public T GetComponent<T>() where T:class=>Spawner as T;
  public Vector3 TransformPoint(Vector3 p)=>p;
  public PurchasableBoat Purchase; public T GetComponentInParent<T>() where T:class=>Purchase as T; public bool IsChildOf(Transform root)=>ReferenceEquals(this,root); }
}
public class PurchasableBoat { public SaveableObject Save; public T GetComponent<T>() where T:class=>Save as T; }
public class SaveableObject { public bool extraSetting; }
public class Port { public static Port[] ports; public static int Lookups; public IslandMarket Market; public T GetComponent<T>() where T:class { Lookups++; return Market as T; } }
public class PrefabsDirectory { public static PrefabsDirectory instance=new PrefabsDirectory(); public Good GetGood(int i)=>new Good(); }
public enum Currency { Local }
public class IslandMarket {
 public bool allowCurrencyConversion=true;
 public int GetPortRegion()=>0;
 public int GetPortIndex()=>Array.FindIndex(Port.ports,p=>p.Market==this);
 public bool HasGood(int i)=>currentSupply[i]>0;
 public int GetBuyPrice(int i)=>10;
 public int GetSellPrice(int i)=>8; public float[] currentSupply; public float goodsSoftCapOverride,supplyPurchaseLimit; public PriceReport[] knownPrices; public int debugTotalGoodsTraded; public int PriceUpdates; public void UpdateSelfPriceReportForPlayer() { PriceUpdates++; if(knownPrices!=null && knownPrices.Length>0 && knownPrices[0]!=null){ knownPrices[0].day=GameState.day; knownPrices[0].approved=true; } } }
public class EconomyUI { public static EconomyUI instance; public IslandMarket SelectedMarket; public int Refreshes,currentSelectedGood; public void RefreshPage() { Refreshes++; } }
public class CurrencyMarket {
 public int GetBuyPriceInCurrency(Currency c,int value,bool fee)=>value;
 public int GetSellPriceInCurrency(Currency c,int value,bool fee)=>value; public static CurrencyMarket instance; public float[] currentPrices; }
public class CurrencyExchangeUI { public static CurrencyExchangeUI instance; public int Refreshes; public void RefreshUI() { Refreshes++; } }
public class PriceReport { public bool approved; public int day; }
public class DebugMarketTracker { public static DebugMarketTracker instance=new DebugMarketTracker(); public static float goodsAmountSoftCap=100; public float positivePriceMult=1,negativePriceMult=1; }
public class ShopArea { public Transform transform=new Transform(); public List<ShipItem> itemsForSale=new List<ShipItem>(); }
public class ShopItemSpawner {
 private ShipItem item; private bool itemAvailableAtShop; private float respawnTimer;
 public Transform transform=new Transform(); public ShipItem itemPrefab;
 public void Stock(ShipItem i) { item=i; itemAvailableAtShop=true; transform.Spawner=this; item.transform.parent=transform; }
 public bool Empty => item==null && !itemAvailableAtShop;
 public float Timer => respawnTimer;
 public bool VanillaCanRestock(float delta) {
  if (respawnTimer>0 && !itemAvailableAtShop) respawnTimer-=delta;
  return !itemAvailableAtShop && respawnTimer<=0;
 }
}
public class BuyItemUI { public static BuyItemUI instance; public ShipItem activeItem; public static implicit operator bool(BuyItemUI ui)=>ui!=null; public void DeactivateUI(){} }
public class ShipItem {
 private Vector3 shopPos; private ShopArea shopArea;
 public void Display(ShopArea a,Vector3 pos){shopArea=a;shopPos=pos;a.itemsForSale.Add(this);}
 public bool sold,Destroyed; public string name; public Transform transform=new Transform(); public object gameObject=>this;
 public ShipItem held; public void DropItem(){}
 public bool SkipDestroy, ThrowAfterDestroy;
 public void DestroyItem() {
  if (SkipDestroy) { ItemPatches.CompleteWarehouseFixture(this,false); return; }
  Destroyed=true; Save.instanceId=0;
  ItemPatches.CompleteWarehouseFixture(this,true);
  if (ThrowAfterDestroy) throw new InvalidOperationException("fixture UI failed after native destruction");
 }
 public SaveablePrefab Save; public T GetComponent<T>() where T:class => Save as T; }
public class ShipItemCrate : ShipItem {}
public class Good { public ShipItem Item; public T GetComponent<T>() where T:class => Item as T; }
public static class ShipItemRegistry { public static IEnumerable<ShipItem> Active()=>new ShipItem[0]; }
public class SaveablePrefab { public int instanceId,prefabIndex; }
public static class GameState { public static object modData; public static bool playing=true, currentlyLoading; public static int day=5; }
namespace LiteNetLib {
 public enum DeliveryMethod { ReliableOrdered }
 public class NetPeer { public List<object> Sent=new List<object>(); public void Send(object m,DeliveryMethod d){Sent.Add(m);} }
}
namespace SailwindCoop.Runtime { public class CoopLog { public struct Repeat {} } }
namespace SailwindCoop {
 public static class Plugin { public static Log Logger=new Log(); }
 public class Log { public void ReportError(string s,Exception e,ref Runtime.CoopLog.Repeat r){throw e;} public void LogWarning(string s){throw new Exception(s);} public void LogInfo(string s){} }
}
namespace SailwindCoop.Net {
 public enum Role { Host,Client } public enum LinkState { Connected,Disconnected }
 [Flags] public enum ModFeatures { None=0,EconomyOverhaul=1,SharedMarkets=2,BetterTradeBook=4,VirtualCrewTrade=8,DedicatedFinancedCargo124=16,EoMarketContinuation124=32 }
 public class CoopNet {
 public static bool IsP2PHost(CoopNet net)=>net!=null && net.State==LinkState.Connected && net.Role==Role.Host;
 public CoopNet(){SessionGateway.Current=this;}
 public class ClockStub { public long LocalTick=1000; public double LocalTimeMs=1000.0; public double OffsetMs; } public ClockStub Clock=new ClockStub();
 public Role Role; public LinkState State; public List<object> Sent=new List<object>();
 public ModFeatures HostModFeatures=ModFeatures.EconomyOverhaul|ModFeatures.SharedMarkets;
 public ModFeatures PeerFeatures=ModFeatures.EconomyOverhaul|ModFeatures.SharedMarkets;
 public uint[] ReadyClientIds(ModFeatures required)=>(PeerFeatures&required)==required ? new uint[]{1} : new uint[0];
 public uint PlayerNetIdForPeer(NetPeer p)=>1;
 public ModFeatures FeaturesOf(NetPeer p)=>PeerFeatures;
 public void RelayExcept(object m,NetPeer except,DeliveryMethod d){Sent.Add(m);}
 public void SendToPlayer(uint id,object m,DeliveryMethod d){Sent.Add(m);} public void Broadcast(object m,DeliveryMethod d){Sent.Add(m);}
 public void SendMod(object m,ModFeatures required,DeliveryMethod d){Sent.Add(m);}
 }
 public struct MarketPort { public short Port; public float Bonus; public float[] Supply; }
 public struct MarketEvent { public short Demand,Good; }
 public struct MarketChange { public short Port,Good; public float Delta; }
 public struct TradeMarketEffect { public short Port,Good; public float Supply; public int Traded; }
 public struct MissionEntry {}
 public class MarketQuotesMsg { public ulong MarketRevision; public short Port; public byte CurrencyIndex; public int[] Buy,Sell; }
 public class TradeBookQuotesMsg : MarketQuotesMsg { public byte LocalCurrency; public bool AllowsConversion; public int[] Available; }
 public sealed class EoMarketContinuation { public struct Clock {public short Port;} public Clock[] Clocks=Array.Empty<Clock>(); public bool IsValid(EconomyStateMsg message)=>message!=null; }
 public class EconomyStateMsg { public object NativeFleet; public EoMarketContinuation NativeContinuation; public const int MaxGoods=1024; public uint AckSeq; public ulong MarketRevision; public bool VanillaStock; public MarketPort[] Ports=new MarketPort[0]; public bool HasFx,HasDemand; public int FxDay; public double[] Rates=new double[0],Basis=new double[0],Smooth=new double[0],Closes=new double[0]; public MarketEvent[] Events; }
 public class EconomyDeltaMsg { public uint Seq; public MarketChange[] Changes=new MarketChange[0]; public double[] Cargo=new double[0],Shops=new double[0],Rates=new double[0]; }
 internal static class CargoTxWire { internal const int NativeLimit=20; }
 public struct CargoLoanTerms { public int Id, Principal; public bool Valid=>Id>0 && Principal>0; }
 public class FinancedCargoMsg { public const int Limit=1024; public bool Enabled; public int[] InstanceIds=new int[0]; public ulong Revision,WorldEpoch; public CargoLoanTerms[] Owned=new CargoLoanTerms[0], Closed=new CargoLoanTerms[0]; }
 public class OfficeStateMsg { public const int MaxBytes=65536; public byte[] Data; }
 public class ShopTakenMsg { public const int RespawnMs=120000; public int PrefabIndex,RemainingMs=RespawnMs; public Vector3 Pos; }
 public class BoatStateMsg { public ushort BoatIndex; public uint NetId; public long Tick; public Vector3 RealPos,RealVel; public Quaternion Rot; }
}
namespace SailwindCoop.Sync {
 // This fixture covers market/finance and ordinary office snapshot mirroring.
 // Tools/OfficeCompatSmoke exercises the real office wage receipt lifecycle.
 public sealed partial class OfficeStateSync {
  private bool OfficeWagesPending => false;
  private void TickWageReceipts() {}
  private void ClearWagePreview() {}
  private void ClearWageReceipts() {}
 }
 internal static class CoordSpace { internal static bool Ready=true; public static Vector3 LocalToReal(Vector3 p)=>p; }
 internal static class ModConsumable { public const int FirstBox=300,FirstUnit=304,RestockMs=120000; }
 internal static class ModApi { internal static class ModApiRuntime {
  public static bool TryGetClassicShelf(int port,int prefab,out long ms,out Vector3 pos){ms=0;pos=default;return false;}
  public static int WorldContentBoxCapacity(int prefab)=>prefab==310?8:0;
 }}
 public partial class ItemSync {
  public static bool HasConsumableTemplate(int prefab)=>prefab==ModConsumable.FirstBox||prefab==310;
  public bool IsClientSession;
  public readonly List<int> Sold=new List<int>();
  public readonly List<ShipItem> GameplayNativeRemovals=new List<ShipItem>();
  internal void ObserveDestroyedStoveFuel(List<ShipItem> fuel)
  { if (fuel != null) throw new InvalidOperationException("Warehouse fixture has no stove fuel"); }
  internal void ObserveCompletedItemDestruction(ShipItem item, bool rangeEviction, bool hookBound, bool gameplayRemoval)
  { if (gameplayRemoval && !rangeEviction) GameplayNativeRemovals.Add(item); }
  public void NotifyClientAuthored(ShipItem item){}
  public void NotifySold(ShipItem item,int id,int prefab){Sold.Add(id);}
 }
 public static class SessionGateway {
  public static bool IsDedicatedActive=>IsDedicatedPlaying;
  // Each test endpoint starts in its own simulated process. Switch Current when
  // exercising a previously created endpoint in this single-process fixture.
  public static CoopNet Current;
  public static bool IsGameplayConnected()=>IsConnected()||IsDedicatedPlaying;
  public static bool SupportsShelfReservations, SupportsTradeBookQuotes, SupportsVanillaWarehouseStockFence, IsDedicatedPlaying, AtomicCargoCredit;
  public static bool DedicatedEconomyAuthority;
  public static bool IsDedicatedCatchingUp => false;
  public static bool IsConnected() => Current != null && Current.State == LinkState.Connected;
  public static bool IsEconomyAuthority() => IsDedicatedPlaying ? DedicatedEconomyAuthority : CoopNet.IsP2PHost(Current);
  public static bool IsBubbleLeader() => CoopNet.IsP2PHost(Current);
  public static bool CanReceiveModState() => IsDedicatedPlaying || (IsConnected() && Current.Role == Role.Client);
  public static bool HasRemoteModFeature(ModFeatures f) => IsConnected() && f != ModFeatures.None && (Current.HostModFeatures & f) == f;
  public static bool HasPeerModFeature(ModFeatures f) => IsConnected() && f != ModFeatures.None && (Current.PeerFeatures & f) == f;
  public static bool HasAnyModPeer(ModFeatures f) => IsConnected() && Current.ReadyClientIds(f).Length > 0;
  public static uint SenderNetId() => Current.PlayerNetIdForPeer(null);
  public static void Send(object m, DeliveryMethod d) => Current.Broadcast(m, d);
  public static void SendMod(object m, ModFeatures req, DeliveryMethod d) => Current.SendMod(m, req, d);
 }
 public static class BoatLocator { public static Transform Boat; public static bool IndicesAuthoritative=true;
 public static Transform FindByIndex(ushort id,out bool unowned){unowned=Boat?.Purchase?.Save?.extraSetting==false;return Boat;} public static int SceneIndexOf(ushort id)=>id; }
 public sealed class CoopSessionContext { public ushort PendingScopedBoat; public bool IsScopedLeasePending(ushort id) => id != 0 && id == PendingScopedBoat; }
 public sealed partial class BoatSync {
 public readonly CoopSessionContext Scoped = new CoopSessionContext();
 private object Auth => Scoped;
 private const float IdlePosEpsilon=0.02f, IdleRotEpsilonDeg=0.15f;
 private CoopNet _net; private readonly CoopNet.ClockStub _clock;private HashSet<ushort> _warnedUnknown=new HashSet<ushort>();
 private Dictionary<ushort,ClientBoat> _clientBoats=new Dictionary<ushort,ClientBoat>();
 public BoatSync(CoopNet net, CoopNet.ClockStub clock){_net=net;_clock=clock;} private bool ShouldSlaveBoat(ushort id)=>_net.Role==Role.Client; private bool InWorld()=>true;public int Tracked=>_clientBoats.Count;
 public class PoseSpy { public void Observe(long a,double b,double c){} public void ObserveIdle(long a,double b,double c){} public void Push(long a,Vector3 b,Quaternion c,Vector3 d){} }
 public struct RemotePoseStub { public void Receive(long tick){} }
 public class ClientBoat { public Transform Boat;public PoseSpy Playback=new PoseSpy(),Net=new PoseSpy();public RemotePoseStub RemotePose;public Vector3 LastRecvPos;public Quaternion LastRecvRot;public long LastRecvTick;public bool HaveRecvPose; }
 private ClientBoat EnsureClientBoat(ushort id,uint netId,Transform boat){ClientBoat c;if(!_clientBoats.TryGetValue(id,out c))_clientBoats[id]=c=new ClientBoat{Boat=boat};return c;}
 private void RestoreClientBoat(ClientBoat c){}
 }
 public class TradePurchaseMsg { public TradeMarketEffect[] Market=new TradeMarketEffect[0]; public EconomyDeltaMsg Overhaul; public int[] PersonalWallet=new int[0],SharedWallet=new int[0]; }
 internal static class BetterTradeBookCompat { internal static bool Ready,Present; }
 // Native Classic and legacy-market fixtures do not negotiate the Dedicated cargo pilot.
 internal static partial class AuthoritativeCargoTradePatches {
  internal static bool RequiresAuthoritativeCargo;
  internal static string LastNotice;
  private static void Notify(string message)=>LastNotice=message;
  internal static IslandMarket ReadSelectedMarket(EconomyUI ui)=>ui?.SelectedMarket;
  internal static bool TryFallbackTrade(EconomyUI ui)=>AllowFallbackTrade(ui);
 }
 internal static class InteractionContext { internal static bool Suppressed; internal static bool HasInput=>false; }
 internal static class DedicatedCargoTradeModule { internal static bool PayoffModifier; }
}
namespace SailwindCoop.Runtime {
 internal sealed partial class CoopBehaviour {
  internal static CoopBehaviour Instance;
  internal CoopNet Net;
  internal bool _sessionIsDedicated, IsDedicatedWorldContext, _loadedDedicatedWorldCopy,
    _loadingDedicatedStagedWorld, _dedicatedSlotSaved, _discardDedicatedWorldOnLoadEnd;
  internal DedicatedCargoPilotStub Dedicated;
  internal sealed class DedicatedCargoPilotStub {
   internal bool SupportsCargoPriceGrid, SupportsNativeCargoQuotes, SupportsCreditPayoff;
   internal CargoTradeStub CargoTrade;
   internal bool HasNativeShelfCooldown => false;
   internal bool NativeShelfIsCooling(int prefabIndex, Vector3 realPos) => throw new InvalidOperationException("The market fixture does not negotiate native shelf cooldowns");
   internal void CancelShelfPanel() {}
  }
  internal sealed class CargoTradeStub {
   internal int PayoffRequests;
   internal ShipItemCrate Selected;
   internal void SelectPayoff(ShipItemCrate crate) { PayoffRequests++; Selected=crate; }
   internal void Select(EconomyUI ui, bool buy, bool economyOverhaul, bool borrow = false, int quantity = 1) => throw new InvalidOperationException("The legacy fixture must not call the Dedicated cargo pilot");
  }
 }
}
namespace SailwindCoop.Sync {
 public static class ItemOwnership {
    public static bool Allowed(Good item) => true;
    public static bool CanUseLocal(object item, string deny = null) => true;
    public static void MarkPurchase(ShipItem item) {}
 }
 public partial class ItemSync { public static ItemSync Instance=new ItemSync();public int Forwarded;public bool ForwardUnseal(ShipItemCrate item){Forwarded++;return true;} public bool ClassicCarrierSaveProtects(ShipItem item)=>false; public IReadOnlyList<TradePurchaseMsg> PendingCargoTradeBatches => Array.Empty<TradePurchaseMsg>(); public bool OverlayCargoTrade(TradePurchaseMsg e)=>false; }
 public static partial class ItemPatches { private static void WarnPatch(string s){throw new Exception(s);}public static bool Forward(ShipItemCrate item,bool run)=>PreUnseal(item,run); }
 internal static partial class EconomyOverhaulCompat {
 private static bool IsClient=>true;
 private static bool IsBubbleFollower=>true;
 private static string HostOnlyText="host", FinancedText="finance";
 private static void Notify(string s){} private static void Fault(string s,Exception e){throw new Exception(s,e);}
 private const int TradeLoan=1,TradeSell=2; private static bool _inTrade,_tradeSelling,_tradeSyncItems; private static HashSet<int> _tradeIds;
 private static readonly List<object> TradeDestroyed=new List<object>();
 private static MethodInfo _tradeQuote; private static FieldInfo _tradeUnits,_tradeCargo;
 public sealed class FakeUnit { public Good Cargo; }
 public sealed class FakeBatch { public List<FakeUnit> Units=new List<FakeUnit>(); }
 private static FakeBatch _batch;
 public static FakeBatch QuoteForTest(object ui,object action,object count)=>_batch;
 public static bool BookSale(ShipItem item){
 _tradeQuote=typeof(EconomyOverhaulCompat).GetMethod("QuoteForTest");
 _tradeUnits=typeof(FakeBatch).GetField("Units");_tradeCargo=typeof(FakeUnit).GetField("Cargo");
 _batch=new FakeBatch();_batch.Units.Add(new FakeUnit{Cargo=new Good{Item=item}});
 return TradeBegin(new object[]{null,2,1});
 }
 public static bool Unseal(ShipItemCrate item)=>RefuseFinancedUnseal(item);
 public static bool Sacrifice(Collider other)=>RefuseFinancedSacrifice(other);
 public static bool Use(ShipItem item){bool result=true;return RefuseFinancedUse(item,ref result);}
 public static ShipItem Sale(ShipItem item){RefuseFinancedSale(ref item);return item;}
 public static void ReportMarketSettingsChange(){}
 public static bool MarketsOn=true, Present=true, AdapterOn=true;
 public static bool NativeLoansReady=true, FinanceReady=true;
 public static CargoLoanTerms LocalTerms;
 public static bool TryLoan(int id,out CargoLoanTerms terms){terms=LocalTerms;return terms.Id==id&&terms.Valid;}
 public static byte[] Office;
 public static bool OfficeWorldReady=>true;
 public static byte[] ReadOffice()=>Office;
 public static bool WriteOffice(byte[] data){Office=data;return true;}
 public static int[] Loans=new int[0]; public static double[] Fx={1,2,3,4};
 public static bool LocalFinanced(ShipItem item)=>item.Save!=null && item.Save.instanceId==7;
 public sealed class LoanRecord { public bool loan; public int id; }
 private static readonly FieldInfo _loanId = typeof(LoanRecord).GetField("id");
 public static int NativeDebits;
 public static void CollectTest(LoanRecord row){
   if(!AllowLoanDebit(row))return;
   NativeDebits++;
   if(BeforeLoanClose(row,out int id)){row.loan=false;AfterLoanClose(row,id);}
 }
 public static Dictionary<int,LoanRecord> TestCargo=new Dictionary<int,LoanRecord>();
 public static int MissionClears;
 private static void MirrorRecords(MissionEntry[] entries){if(entries.Length==0)MissionClears++;}
 private static FieldInfo _creditCargo,_creditLoan;
 private static FieldInfo Field(string type,string name)=>name=="Cargo"?typeof(EconomyOverhaulCompat).GetField("TestCargo"):typeof(LoanRecord).GetField("loan");
 public static int LoanScans, FxScans, PriceRefreshes;
 public static bool ReadFinanced(HashSet<int> ids){LoanScans++;ids.Clear();ids.UnionWith(Loans);return true;}
 public static double[] ReadFx(out int day,out double[] rates,out double[] basis,out double[] smooth,out double[] closes){FxScans++;day=5; rates=(double[])Fx.Clone();basis=smooth=(double[])rates.Clone();closes=new double[0];return rates;}
 public static MarketEvent[] ReadDemand(out double[] view){view=Continuation==null?null:new double[]{0};return new MarketEvent[0];}
 public static float MarketBonus(int p)=>0;
 public static bool RefreshMarket(IslandMarket m){PriceRefreshes++;int port=Array.FindIndex(Port.ports,p=>p.Market==m);if(m.knownPrices==null)m.knownPrices=new PriceReport[Port.ports.Length]; if(m.knownPrices[port]==null)m.knownPrices[port]=new PriceReport();m.knownPrices[port].day=GameState.day;m.knownPrices[port].approved=true;return true;}
 public static void CheckDemand(int p,int g){} public static void RefreshTradeBook(){} public static void AddFx(double[] a,double[] b,double[] c){}
 public static bool PreservedFxPressure;
 public static double[] CargoPressure = new double[4], ShopPressure = new double[4];
 public static int NativeFxDay;
 public static bool RestoreGrantedPressure(DedicatedFxGrant grant,out bool expired){
  expired=NativeFxDay>grant.Day;
  return grant.Replace(NativeFxDay,CargoPressure,ShopPressure);
 }
 public static bool SetMarketBonus(int p,float b)=>false;
 public static bool WriteFx(int d,double[] a,double[] b,double[] c,double[] e,bool preservePressure){if(Continuation!=null && preservePressure && d<NativeFxDay)return false;Fx=a;NativeFxDay=d;PreservedFxPressure=preservePressure;return true;}
 public static void WriteDemand(MarketEvent[] e){}
 public static bool NativeOrdinaryMarketQuotes=true, BoundMarketSettingsReady=true;
 public static bool WaitingForFleet, FleetWriter;
 public static object NativeFleetWorld;
 public static bool HasFleetWriter()=>FleetWriter;
 public static bool AwaitingFleetSeed()=>WaitingForFleet;
 public static bool TryPairTraderFleet(EconomyStateMsg message){message.NativeFleet=new object();return !WaitingForFleet;}
 public static int NativeOrdinaryMarketCurrency(IslandMarket market)=>market.GetPortRegion();
 public static bool NativeOrdinaryPurchaseAllowed(IslandMarket market,int good)=>true;
 public static int NativeOrdinaryMarketUnit(IslandMarket market,int good,float stock,int currency,bool buy)=>
    buy? market.GetBuyPrice(good):market.GetSellPrice(good);
 public static EoMarketContinuation Continuation;
 public static EoMarketContinuation ReadMarketContinuation()=>Continuation;
 public static bool RestoreMarketContinuation(EoMarketContinuation state,int day,MarketEvent[] events)=>state!=null;
 public static void ReadFxQueues(out double[] a,out double[] b,out double[] c){a=b=new double[0];c=(double[])Fx.Clone();}
 }
}
public static class CompatChecks {
 static int passed;
 static void Check(bool ok,string name){if(!ok)throw new Exception(name);passed++;Console.WriteLine("PASS "+name);}
 static MarketSync Client(out CoopNet net){
 Time.unscaledTime=0; Port.ports=new[]{new Port{Market=new IslandMarket{currentSupply=new float[]{10}}},new Port{Market=new IslandMarket{currentSupply=new float[]{20}}}};
 net=new CoopNet{Role=Role.Client}; var sync=new MarketSync(net);
 sync.OnEconomyState(new EconomyStateMsg{Ports=new[]{new MarketPort{Port=0,Supply=new float[]{10}},new MarketPort{Port=1,Supply=new float[]{20}}},HasFx=true,Rates=new double[]{1,2,3,4},Basis=new double[]{1,2,3,4},Smooth=new double[]{1,2,3,4}});
 return sync;
 }
 static void Trade(MarketSync sync,int port,float delta){sync.BeginTrade();Port.ports[port].Market.currentSupply[0]+=delta;sync.EndTrade();}
 public static void Run(){
 SessionGateway.IsDedicatedPlaying=true;SessionGateway.DedicatedEconomyAuthority=true;
 var officeHostNet=new CoopNet{Role=Role.Client,State=LinkState.Connected};
 var offices=new OfficeStateSync();
 Time.unscaledTime=0;EconomyOverhaulCompat.Office=new byte[]{1,2};offices.Tick();
 EconomyOverhaulCompat.Office=null;Time.unscaledTime=2;offices.Tick();
 Check(officeHostNet.Sent.Count==1,"temporary office read failure preserves the last snapshot");
 EconomyOverhaulCompat.Office=new byte[0];Time.unscaledTime=4;offices.Tick();
 Time.unscaledTime=6;offices.Tick();
 Check(officeHostNet.Sent.Count==2 && ((OfficeStateMsg)officeHostNet.Sent[1]).Data.Length==0,"clearing offices sends one empty snapshot");
 var officeGuest=new OfficeStateSync();
 EconomyOverhaulCompat.Office=new byte[]{1,2};officeGuest.Receive((OfficeStateMsg)officeHostNet.Sent[1]);
 Check(EconomyOverhaulCompat.Office.Length==2,"current office authority ignores a reflected baseline");
 SessionGateway.DedicatedEconomyAuthority=false;
 officeGuest.Receive((OfficeStateMsg)officeHostNet.Sent[1]);
 Check(EconomyOverhaulCompat.Office.Length==0,"guest applies the empty office snapshot");
 SessionGateway.IsDedicatedPlaying=false;
 CoopNet net;var sync=Client(out net);
 Trade(sync,0,-1);sync.OnEconomyState(new EconomyStateMsg{AckSeq=1});
 Check(Port.ports[0].Market.currentSupply[0]==10,"ack-only stock restores host base after compensating trades");
 sync=Client(out net);Trade(sync,0,-1);Trade(sync,0,-2);
 sync.OnEconomyState(new EconomyStateMsg{AckSeq=1});
 Check(Port.ports[0].Market.currentSupply[0]==8,"partial acknowledgement preserves only remaining trade");
 sync.OnEconomyState(new EconomyStateMsg{AckSeq=2});
 Check(Port.ports[0].Market.currentSupply[0]==10,"second ack-only reply removes the final overlay");
 sync=Client(out net);Trade(sync,0,-1);Trade(sync,1,-3);
 sync.OnEconomyState(new EconomyStateMsg{AckSeq=1,Ports=new[]{new MarketPort{Port=1,Supply=new float[]{25}}}});
 Check(Port.ports[0].Market.currentSupply[0]==10 && Port.ports[1].Market.currentSupply[0]==22,"acknowledged port and unrelated pending port reconcile independently");
 sync=Client(out net);sync.BeginTrade();EconomyOverhaulCompat.Fx[0]+=.25;sync.EndTrade();
 sync.OnEconomyState(new EconomyStateMsg{AckSeq=1});
 Check(EconomyOverhaulCompat.Fx[0]==1,"ack-only exchange restores base rates after compensating exchange");
 sync=Client(out net);sync.BeginTrade();EconomyOverhaulCompat.Fx[0]+=.25;sync.EndTrade();
 sync.BeginTrade();EconomyOverhaulCompat.Fx[0]+=.5;sync.EndTrade();sync.OnEconomyState(new EconomyStateMsg{AckSeq=1});
 Check(EconomyOverhaulCompat.Fx[0]==1.5,"partial exchange acknowledgement preserves the remaining rate overlay");
 sync.Clear();sync.OnEconomyState(new EconomyStateMsg{AckSeq=2});
 Check(EconomyOverhaulCompat.Fx[0]==1.5,"session clear discards old host currency base");
 sync=Client(out net);Trade(sync,0,-1);
 var hostNet=new CoopNet{Role=Role.Host};var host=new MarketSync(hostNet);Port.ports[0].Market.currentSupply[0]=10;host.Tick();hostNet.Sent.Clear();
 Port.ports[0].Market.currentSupply[0]++;host.OnEconomyDelta((EconomyDeltaMsg)net.Sent[0],new NetPeer());Time.unscaledTime=1;host.Tick();
 SessionGateway.Current=net;
 var reply=(EconomyStateMsg)hostNet.Sent[0];sync.OnEconomyState(reply);
 Check(reply.AckSeq==1 && reply.Ports.Length==0 && Port.ports[0].Market.currentSupply[0]==10,"actual host ack-only reply reconciles on actual client");
 Check(!ItemSync.CanDispatchCargoTrade(3,false,true) && ItemSync.CanDispatchCargoTrade(-1,false,true) &&
      ItemSync.CanDispatchCargoTrade(3,true,false),"Classic pending order pauses on legacy host without blocking vanilla/virtual crew queue");
 var stat=new ClassicEconomyReputation();
 var worldFees=new Dictionary<string,string>{{"unrelated","keep"}};
 var earned=new List<ClassicReputationDelta>();
 ClassicEconomyReputation.RecordAward(earned,4,0,45);
 ClassicEconomyReputation.RecordAward(earned,4,3,200);
 ClassicEconomyReputation.RecordAward(earned,4,-1,88);
 ClassicEconomyReputation.RecordAward(earned,4,4,88);
 Check(stat.Add(worldFees,90,76561234567890123ul,4,earned) && stat.Read(worldFees,91,76561234567890124ul,4).All(x=>x==0),
      "Classic tariff reputation uses separately earned accounts, not the host's reputation");
 var restarted=new ClassicEconomyReputation();
 Check(restarted.Read(worldFees,7,76561234567890123ul,4).SequenceEqual(new[]{45,0,0,200}) &&
      restarted.Read(new Dictionary<string,string>(),7,76561234567890123ul,4).All(x=>x==0),
      "Classic Steam reputation survives reconnect/reload only in the same host world");
 Check(stat.Add(worldFees,90,0,4,earned) && stat.Read(worldFees,91,0,4).All(x=>x==0) &&
      restarted.Read(worldFees,90,0,4).All(x=>x==0),"Classic LAN reputation cannot be claimed by an unauthenticated reconnect");
 stat.Clear();
 Check(stat.Read(worldFees,90,0,4).All(x=>x==0),"Classic LAN tariff ledger expires with the session");
 stat.Add(worldFees,90,76561234567890123ul,4,new[]{
      new ClassicReputationDelta(0,int.MaxValue),new ClassicReputationDelta(3,int.MinValue)});
 var ordered=new List<ClassicReputationDelta>();
 var abandoned=new List<ClassicReputationDelta>{new ClassicReputationDelta(0,-1000000)};
 var callbacks=0;
 ClassicEconomyReputation.CompleteAwardScope(ordered,abandoned,true,_=>callbacks++);
 ClassicEconomyReputation.CompleteAwardScope(ordered,
      new List<ClassicReputationDelta>{new ClassicReputationDelta(0,int.MaxValue)},false,_=>callbacks++);
 ClassicEconomyReputation.RecordAward(ordered,4,0,100);
 ClassicEconomyReputation.CompleteAwardScope(null,ordered,true,awards=>{
     callbacks++;
     stat.Add(worldFees,7,76561234567890124ul,4,awards);
 });
 Check(callbacks==1 && stat.Read(worldFees,7,76561234567890124ul,4)[0]==100,
     "Classic nested mission penalties apply exactly once before later rewards; failed scopes do not affect standings");
 Check(stat.Read(worldFees,90,76561234567890123ul,4).SequenceEqual(new[]{999999,0,0,0}),
      "Native Classic award is capped against recipient rather than capped host points");
 var guestView=new Dictionary<string,string>(worldFees);
 Check(ClassicEconomyReputation.StripFromGuestSnapshot(guestView) && guestView.Count==1 && guestView["unrelated"]=="keep" &&
      worldFees.Count==3,"Classic save transfer keeps personal tariff history on the host");
 var feeLevels=new byte[]{9,1,4,10};
 Check(EconomyOverhaulCompat.TryClassicFeeLevel(feeLevels,1,3,out int level) && level==10 &&
      !EconomyOverhaulCompat.TryClassicFeeLevel(feeLevels,0,3,out _) &&
      !EconomyOverhaulCompat.TryClassicFeeLevel(feeLevels,1,4,out _) &&
      !EconomyOverhaulCompat.TryClassicFeeLevel(null,1,0,out _),
      "Classic uses the host Chronos fee context only inside trade-book quotes after the baseline");
 var classic=new TradePurchaseMsg{SharedWallet=new[]{-31,0,-2,0}};
 var bill=new long[]{-31,0,-2,0};var funds=new[]{31,2,2,0};
 Check(EconomyOverhaulCompat.ClassicOrderMatches(classic,bill,true,funds),"Classic host accepts exact shared quote and second-currency cart fee");
 funds[0]--;
 Check(!EconomyOverhaulCompat.ClassicOrderMatches(classic,bill,true,funds),"Classic simultaneous purchases cannot overdraw shared wallet");
 Check(!EconomyOverhaulCompat.ClassicOrderMatches(classic,bill,false,funds),"Classic shared receipts cannot debit a personal-wallet session");
 classic.PersonalWallet=classic.SharedWallet;classic.SharedWallet=new int[0];
 Check(EconomyOverhaulCompat.ClassicOrderMatches(classic,bill,false,null),"Classic personal charge does not read the host wallet");
 bill[0]++;
 Check(!EconomyOverhaulCompat.ClassicOrderMatches(classic,bill,false,null),"Classic stale price rejected before commit");
 Check(EconomyOverhaulCompat.ClassicStockStep(true,0,false)==-1 && EconomyOverhaulCompat.ClassicStockStep(true,3,false)==-.5f &&
       EconomyOverhaulCompat.ClassicStockStep(true,3,true)==0 && EconomyOverhaulCompat.ClassicStockStep(false,3,false)==1,
       "Classic office purchases draw half supply or use daily allowance while sales replenish one unit");
 SessionGateway.Current=hostNet;
 host.OnEconomyDelta((EconomyDeltaMsg)net.Sent[0],new NetPeer());host.Tick();
 Check(Port.ports[0].Market.currentSupply[0]==10 && ((EconomyStateMsg)hostNet.Sent.Last()).AckSeq==1,"duplicate Classic market delta re-acks without changing supply");
 net=new CoopNet{Role=Role.Client};var finance=new FinancedCargoSync(net);var item=new ShipItem{Save=new SaveablePrefab{instanceId=7}};
 Check(finance.Blocks(item),"before baseline the loaded loan record protects cargo");
 EconomyOverhaulCompat.TestCargo[7]=new EconomyOverhaulCompat.LoanRecord{loan=true};
 EconomyOverhaulCompat.TestCargo[99]=new EconomyOverhaulCompat.LoanRecord{loan=true};
 finance.Receive(new FinancedCargoMsg{Enabled=true,InstanceIds=new[]{99}});
 Check(!EconomyOverhaulCompat.TestCargo[7].loan && EconomyOverhaulCompat.TestCargo[99].loan,"host snapshot clears settled local EO marker but preserves current debt");
 Check(!finance.Blocks(item),"host removal overrides stale local loan record");item.Save.instanceId=99;
 Check(finance.Blocks(item),"new host loan blocks use without any local EO record");
 var altarContact=new Collider{Item=item};
 Check(!EconomyOverhaulCompat.Sacrifice(altarContact),"altar trigger refuses host-financed cargo without a local credit record");
 Check(EconomyOverhaulCompat.Sacrifice(new Collider()) && EconomyOverhaulCompat.Sacrifice(null),"finance guard leaves non-item altar contacts alone");
 Check(!EconomyOverhaulCompat.Unseal(new ShipItemCrate{Save=item.Save}),"production unseal guard refuses new host loan before relay");
 var crate=new ShipItemCrate{Save=item.Save};ItemPatches.Forward(crate,EconomyOverhaulCompat.Unseal(crate));
 Check(ItemSync.Instance.Forwarded==0,"production PreUnseal does not relay when finance guard skipped original");
 var payoff = new CoopBehaviour.CargoTradeStub();
 CoopBehaviour.Instance = new CoopBehaviour { Dedicated = new CoopBehaviour.DedicatedCargoPilotStub { CargoTrade = payoff } };
 DedicatedCargoTradeModule.PayoffModifier=true;
 Check(!EconomyOverhaulCompat.Unseal(crate) && payoff.PayoffRequests==0, "legacy server never receives a repayment request");
 CoopBehaviour.Instance.Dedicated.SupportsCreditPayoff=true;
 InteractionContext.Suppressed=true;
 Check(!EconomyOverhaulCompat.Unseal(crate) && payoff.PayoffRequests==0, "remote projection never requests repayment");
 InteractionContext.Suppressed=false;
 DedicatedCargoTradeModule.PayoffModifier=false;
 Check(!EconomyOverhaulCompat.Unseal(crate) && payoff.PayoffRequests==0, "unmodified unseal cannot submit repayment");
 DedicatedCargoTradeModule.PayoffModifier=true;
 Check(!EconomyOverhaulCompat.Unseal(crate) && payoff.PayoffRequests==1 && ReferenceEquals(payoff.Selected,crate),
       "modified unseal selects exactly the locked collateral without opening it");
 DedicatedCargoTradeModule.PayoffModifier=false;
 CoopBehaviour.Instance=null;
 Check(!EconomyOverhaulCompat.Use(item),"production Loans.Use guard reads host loan ids");
 Check(EconomyOverhaulCompat.Sale(item)==null,"production shop guard nulls item before EO prefix can sell it");
 Check(!EconomyOverhaulCompat.BookSale(item),"production book guard refuses financed Quote units before settlement");
 finance.Receive(new FinancedCargoMsg{Enabled=true});Check(!finance.Blocks(item),"host repayment releases cargo");
 Check(EconomyOverhaulCompat.Sacrifice(altarContact),"altar permits cargo once the host settles its loan");
 Check(!EconomyOverhaulCompat.TestCargo[99].loan,"repaid cargo no longer has a local EO loan to deduct again on sale");
 Check(EconomyOverhaulCompat.Unseal(new ShipItemCrate{Save=item.Save}) && EconomyOverhaulCompat.Use(item) && EconomyOverhaulCompat.Sale(item)==item,"production guards permit ordinary repaid cargo");
 ItemPatches.Forward(crate,EconomyOverhaulCompat.Unseal(crate));Check(ItemSync.Instance.Forwarded==1,"ordinary repaid crate still relays once");
 net.HostModFeatures=ModFeatures.None;Check(!finance.Blocks(item),"host without EO leaves ordinary cargo usable");
 EconomyOverhaulCompat.TestCargo[99].loan=true;
 EconomyOverhaulCompat.OnGuestWorldLoaded();
 Check(EconomyOverhaulCompat.TestCargo[99].loan && EconomyOverhaulCompat.MissionClears==0,
       "an unconfirmed session cannot clear local loan or mission metadata");
 SessionGateway.IsDedicatedPlaying=true;
 EconomyOverhaulCompat.OnGuestWorldLoaded();
 Check(!EconomyOverhaulCompat.TestCargo[99].loan && EconomyOverhaulCompat.MissionClears==1 && net.Sent.Count==0,
       "mixed guest load clears stale loan and mission metadata without a packet");
 net.HostModFeatures=ModFeatures.EconomyOverhaul;
 EconomyOverhaulCompat.TestCargo[99].loan=true;
 EconomyOverhaulCompat.OnGuestWorldLoaded();
 SessionGateway.IsDedicatedPlaying=false;
 Check(EconomyOverhaulCompat.TestCargo[99].loan && EconomyOverhaulCompat.MissionClears==1,
       "EO host leaves cleanup to the authoritative baseline");
 finance.Receive(new FinancedCargoMsg{Enabled=true,InstanceIds=new[]{99}});net.State=LinkState.Disconnected;
 Check(!finance.Blocks(item),"disconnect restores local play");net.State=LinkState.Connected;finance.Clear();
 Check(!finance.Blocks(item),"new session does not retain old host loan ids");
 hostNet=new CoopNet{Role=Role.Host};finance=new FinancedCargoSync(hostNet);EconomyOverhaulCompat.Loans=new[]{99};finance.Tick(true);
 Check(EconomyOverhaulCompat.Sacrifice(altarContact),"host altar retains its authoritative collection and destruction path");
 Check(hostNet.Sent.Count==1 && ((FinancedCargoMsg)hostNet.Sent[0]).InstanceIds.SequenceEqual(new[]{99}),"host publishes newly financed cargo immediately");
 finance.Tick(true);Check(hostNet.Sent.Count==1,"unchanged loans do not create duplicate broadcasts");
 EconomyOverhaulCompat.Loans=new int[0];finance.Tick(true);Check(hostNet.Sent.Count==2,"closing the last loan publishes an empty snapshot");
 var peer=new NetPeer();EconomyOverhaulCompat.Loans=new[]{42};finance.SendBaseline(peer);
 Check(((FinancedCargoMsg)peer.Sent.Single()).InstanceIds.SequenceEqual(new[]{42}),"joining guest receives fresh loan ids independently of scan timer");
 var previousCoop = CoopBehaviour.Instance;
 try
 {
   CoopBehaviour.Instance = new CoopBehaviour { _loadedDedicatedWorldCopy = true };
   int baselineScans = EconomyOverhaulCompat.LoanScans, baselineSends = hostNet.Sent.Count;
   var staleJoin = new NetPeer();
   finance.Tick(true);
   finance.SendBaseline(staleJoin);
   Check(staleJoin.Sent.Count==0 && hostNet.Sent.Count==baselineSends && EconomyOverhaulCompat.LoanScans==baselineScans,
     "a detached WorldServer copy cannot scan or send through an explicitly supplied Classic adapter");
 }
 finally { CoopBehaviour.Instance = previousCoop; }
 var quietNet=new CoopNet{Role=Role.Host,PeerFeatures=ModFeatures.None};var quietFinance=new FinancedCargoSync(quietNet);
 var quietMarket=new MarketSync(quietNet);var quietPeer=new NetPeer();
 int loanScans=EconomyOverhaulCompat.LoanScans,fxScans=EconomyOverhaulCompat.FxScans;
 quietFinance.Tick(true);quietFinance.SendBaseline(quietPeer);quietMarket.Tick();
 Check(quietNet.Sent.Count==0 && quietPeer.Sent.Count==0 && EconomyOverhaulCompat.LoanScans==loanScans && EconomyOverhaulCompat.FxScans==fxScans,
       "host skips market and finance work when no guest supports it");
 EconomyOverhaulCompat.Present=false;EconomyOverhaulCompat.MarketsOn=false;
 quietNet.PeerFeatures=ModFeatures.EconomyOverhaul|ModFeatures.SharedMarkets;Time.unscaledTime+=2;
 quietFinance.Tick(true);quietFinance.SendBaseline(quietPeer);quietMarket.Tick();
 Check(quietNet.Sent.Count==1 && quietNet.Sent[0] is EconomyStateMsg vm0 && vm0.VanillaStock &&
       quietPeer.Sent.Count==0 && EconomyOverhaulCompat.LoanScans==loanScans && EconomyOverhaulCompat.FxScans==fxScans,
       "host without EO shares vanilla markets to connected guests while skipping EO scans");
 // Vanilla live economy: P2P client buys water, host applies delta and publishes updated stock, FX rates sync too.
 CurrencyMarket.instance=new CurrencyMarket{currentPrices=new[]{1f,0.5f,0.5f,2f}};
 CurrencyExchangeUI.instance=new CurrencyExchangeUI();
 EconomyUI.instance=new EconomyUI();
 Port.ports=new[]{new Port{Market=new IslandMarket{currentSupply=new[]{20f},knownPrices=new[]{new PriceReport()}}}};
 var vHostNet=new CoopNet{Role=Role.Host,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
 var vClientNet=new CoopNet{Role=Role.Client,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
 var vHost=new MarketSync(vHostNet); var vClient=new MarketSync(vClientNet);
 SessionGateway.Current=vHostNet;
 Time.unscaledTime+=2; vHost.Tick();
 var vSeed=(EconomyStateMsg)vHostNet.Sent.Single();
 Check(vSeed.VanillaStock && vSeed.Ports.Single().Supply[0]==20f && vSeed.HasFx && vSeed.Rates[0]==1.0,
       "vanilla P2P host publishes live port stock and currency rates without any mods");
 SessionGateway.Current=vClientNet;
 vClient.OnEconomyState(vSeed);
 Check(vClient.Mirrors && vClient.MirrorsVanilla && Port.ports[0].Market.PriceUpdates==1 && EconomyUI.instance.Refreshes==1,
       "vanilla P2P client mirrors markets and refreshes EconomyUI on snapshot");
 vClient.BeginTrade();
 Port.ports[0].Market.currentSupply[0]-=2f;
 CurrencyMarket.instance.currentPrices[0]+=0.1f;
 vClient.EndTrade();
 var vDelta=(EconomyDeltaMsg)vClientNet.Sent.Single();
 Check(vDelta.Changes.Single().Delta==-2f && Math.Abs(vDelta.Rates[0]-0.1)<0.001,
       "vanilla client sends stock and currency trade deltas");
 Port.ports[0].Market.currentSupply[0]=20f; CurrencyMarket.instance.currentPrices[0]=1f;
 vHostNet.Sent.Clear();
 SessionGateway.Current=vHostNet;
 vHost.OnEconomyDelta(vDelta,new NetPeer());
 Check(Port.ports[0].Market.currentSupply[0]==18f && Math.Abs(CurrencyMarket.instance.currentPrices[0]-1.1f)<0.001f,
       "vanilla P2P host applies client stock and currency deltas immediately");
 Time.unscaledTime+=2; vHost.Tick();
 var vReply=(EconomyStateMsg)vHostNet.Sent.Single();
 Check(vReply.VanillaStock && vReply.AckSeq==vDelta.Seq && vReply.Ports.Single().Supply[0]==18f,
       "vanilla P2P host broadcasts updated supply and acknowledges client trade");
 // Vanilla live economy on Dedicated: both economy authority and non-authority send trades as deltas and receive canonical stock.
 SessionGateway.IsDedicatedPlaying=true;SessionGateway.DedicatedEconomyAuthority=true;
 var vDedNet=new CoopNet{Role=Role.Client,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
 var vDed=new MarketSync();
 Port.ports[0].Market.currentSupply[0]=20f;
 vDed.BeginTrade();
 Port.ports[0].Market.currentSupply[0]-=3f;
 vDed.EndTrade();
 Check(vDedNet.Sent.Count==2 && vDedNet.Sent[0] is EconomyStateMsg vs0 && vs0.VanillaStock &&
       vDedNet.Sent[1] is EconomyDeltaMsg && ((EconomyDeltaMsg)vDedNet.Sent[1]).Changes.Single().Delta==-3f,
       "vanilla dedicated economy authority seeds market and sends its own trade as a delta");
 var vd1=(EconomyDeltaMsg)vDedNet.Sent[1];
 vDed.OnEconomyState(new EconomyStateMsg{VanillaStock=true,MarketRevision=2,Ports=new[]{new MarketPort{Port=0,Supply=new[]{18f}}}});
 Check(Port.ports[0].Market.currentSupply[0]==15f,
       "vanilla dedicated authority preserves its pending water buy over concurrent remote buy");
 vDed.OnEconomyState(new EconomyStateMsg{VanillaStock=true,MarketRevision=3,AckSeq=vd1.Seq,Ports=new[]{new MarketPort{Port=0,Supply=new[]{15f}}}});
 Check(Port.ports[0].Market.currentSupply[0]==15f,
       "vanilla dedicated authority converges cleanly when its buy is acknowledged");
 // Non-authority immediately mirrors on EconomyAuthority=false before first snapshot and refreshes EconomyUI once per multi-port snapshot.
 SessionGateway.DedicatedEconomyAuthority=false;
 var vFollowerNet=new CoopNet{Role=Role.Client,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
 var vFollower=new MarketSync();
 vFollower.OnEconomyAuthorityChanged(false);
 Check(vFollower.Mirrors && vFollower.MirrorsVanilla,
       "dedicated non-authority mirrors vanilla markets immediately on initial EconomyAuthority=false");
 EconomyUI.instance.Refreshes=0;
 Port.ports=new[]{new Port{Market=new IslandMarket{currentSupply=new[]{10f},knownPrices=new[]{new PriceReport()}}},
                  new Port{Market=new IslandMarket{currentSupply=new[]{20f},knownPrices=new[]{new PriceReport(),new PriceReport()}}}};
 vFollower.OnEconomyState(new EconomyStateMsg{VanillaStock=true,MarketRevision=4,
     Ports=new[]{new MarketPort{Port=0,Supply=new[]{8f}},new MarketPort{Port=1,Supply=new[]{19f}}}});
 Check(EconomyUI.instance.Refreshes==1 && Port.ports[0].Market.currentSupply[0]==8f && Port.ports[1].Market.currentSupply[0]==19f,
       "multi-port vanilla snapshot refreshes EconomyUI once per packet");
 // Cold Dedicated native stock: using the trade UI is not required for initial seed or retries.
 SessionGateway.SupportsVanillaWarehouseStockFence=true;
 SessionGateway.DedicatedEconomyAuthority=true;
 net=new CoopNet{Role=Role.Client,State=LinkState.Connected,HostModFeatures=ModFeatures.None};
 var warehouseSync=new MarketSync(net);
 var warehouseMarket=new IslandMarket{currentSupply=new[]{8f,9f},knownPrices=new[]{new PriceReport()}};
 Port.ports=new[]{new Port{Market=warehouseMarket}};
 var warehouseUi=new EconomyUI{SelectedMarket=warehouseMarket,currentSelectedGood=1};
 warehouseSync.OnEconomyAuthorityChanged(true);
 Check(!AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi) &&
       !string.IsNullOrEmpty(AuthoritativeCargoTradePatches.LastNotice) && net.Sent.Count==0 && warehouseMarket.currentSupply[1]==9f,
    "negotiated vanilla sale and purchase wait without mutating an unseeded market");
 Time.unscaledTime+=2; warehouseSync.Tick();
 Check(net.Sent.OfType<EconomyStateMsg>().Single().Ports.Single().Supply[1]==9f &&
       !AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi),"first elected authority offers stock before any trade; a send is not an ACK");
 warehouseSync.OnEconomyState(new EconomyStateMsg{VanillaStock=true,MarketRevision=1,AckSeq=7});
 Time.unscaledTime+=2; warehouseSync.Tick();
 Check(net.Sent.OfType<EconomyStateMsg>().Count()==2 &&
       net.Sent.OfType<EconomyStateMsg>().Last().MarketRevision==1 &&
       !AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi),"empty acknowledgement rebases but does not stop the missing seed retry");
 warehouseSync.OnEconomyState(new EconomyStateMsg{VanillaStock=true,MarketRevision=2,
    Ports=new[]{new MarketPort{Port=0,Supply=new[]{3f,4f}}}});
 Check(AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi) && warehouseMarket.currentSupply[1]==4f,
    "accepted stock painted into the selected array opens the vanilla trade");
 warehouseUi.currentSelectedGood=2;
 Check(!AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi),"out-of-range product never passes the painted stock fence");
 warehouseUi.currentSelectedGood=1;
 warehouseMarket.currentSupply=new[]{80f,90f};
 Check(!AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi),"replacement market array must not spend against defaults");
 Time.unscaledTime+=2; warehouseSync.Tick();
 Check(AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi) && warehouseMarket.currentSupply[1]==4f,
    "normal retry repaints the replacement and re-opens trade without a user order");
 warehouseSync.Clear();
 Check(!AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi),"session clear drops old stock evidence");
 SessionGateway.SupportsVanillaWarehouseStockFence=false;
 Check(AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi),"dedicated servers without the capability preserve fallback trading");
 SessionGateway.SupportsVanillaWarehouseStockFence=true;
 SessionGateway.IsDedicatedPlaying=false;
 Check(AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi),"Classic fallback never uses the Dedicated readiness fence");
 SessionGateway.IsDedicatedPlaying=true;
 BetterTradeBookCompat.Present=true;
 Check(AuthoritativeCargoTradePatches.TryFallbackTrade(warehouseUi),"BetterTradeBook keeps its previous trade path");
 BetterTradeBookCompat.Present=false;
 EconomyOverhaulCompat.Present=true;
 Check(!MarketSync.UsesVanillaWarehouseStockFence,"Economy Overhaul keeps its existing separate stock policy");
 EconomyOverhaulCompat.Present=false;
 SessionGateway.SupportsVanillaWarehouseStockFence=false;
 // Stale unacknowledged pending trade on dedicated authority times out instead of deadlocking TickHost forever.
 SessionGateway.DedicatedEconomyAuthority=true;
 var vTimeoutNet=new CoopNet{Role=Role.Client,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
 var vTimeout=new MarketSync(vTimeoutNet);
 Time.unscaledTime=100f;
 vTimeout.BeginTrade(); Port.ports[0].Market.currentSupply[0]-=1f; vTimeout.EndTrade();
 vTimeoutNet.Sent.Clear();
 Time.unscaledTime=102f; vTimeout.Tick();
 Check(vTimeoutNet.Sent.Count==0,"pending trade holds authority TickHost within timeout");
 Time.unscaledTime=111f; Port.ports[0].Market.currentSupply[0]-=1f; vTimeout.Tick();
 Check(vTimeoutNet.Sent.Count==1 && vTimeoutNet.Sent[0] is EconomyStateMsg,"unacknowledged pending trade expires after timeout without deadlocking authority");
 // Non-authority client pending trade also expires after timeout and restores canonical host stock.
 SessionGateway.DedicatedEconomyAuthority=false;
 Port.ports[0].Market.currentSupply[0]=8f;
 Time.unscaledTime=0f;
 vFollower.BeginTrade(); Port.ports[0].Market.currentSupply[0]-=2f; vFollower.EndTrade();
 Check(Port.ports[0].Market.currentSupply[0]==6f,"follower sees local trade immediately while pending");
 Time.unscaledTime=11f; vFollower.Tick();
 Check(Port.ports[0].Market.currentSupply[0]==8f,"follower unacknowledged trade started at t=0 expires and restores canonical stock");
 SessionGateway.IsDedicatedPlaying=false;SessionGateway.DedicatedEconomyAuthority=false;
 CurrencyMarket.instance=null;CurrencyExchangeUI.instance=null;EconomyUI.instance=null;
 EconomyOverhaulCompat.Present=true;EconomyOverhaulCompat.MarketsOn=true;
 SessionGateway.IsDedicatedPlaying=true;SessionGateway.DedicatedEconomyAuthority=true;
 net=new CoopNet{Role=Role.Client};sync=new MarketSync();finance=new FinancedCargoSync();
 EconomyOverhaulCompat.Loans=new[]{99};item.Save.instanceId=99;
 Check(!finance.Blocks(item),"dedicated economy leader retains its native loan handling");
 Port.ports=new[]{new Port{Market=new IslandMarket{currentSupply=new[]{20f}}}};
 sync.Tick();net.Sent.Clear();
 sync.OnEconomyState(new EconomyStateMsg{MarketRevision=2,Ports=new[]{new MarketPort{Port=0,Supply=new[]{16f}}},
     HasFx=true,Rates=new[]{1.25,1.0,1.0,1.0}});
 Check(Port.ports[0].Market.currentSupply[0]==16 && EconomyOverhaulCompat.Fx[0]==1.25,
       "dedicated economy leader applies canonical stock and rates");
 sync.BeginTrade();
 Port.ports[0].Market.currentSupply[0]-=3f;
 EconomyOverhaulCompat.Fx[0]+=.25;
 sync.EndTrade();
 var authorityTrade=(EconomyDeltaMsg)net.Sent.Single();
 Check(authorityTrade.Changes.Single().Delta==-3f && authorityTrade.Rates[0]==.25,
       "leader sends its own trade as stock and FX deltas");
 sync.OnEconomyState(new EconomyStateMsg{MarketRevision=3,Ports=new[]{new MarketPort{Port=0,Supply=new[]{14f}}},
     HasFx=true,Rates=new[]{1.5,1.0,1.0,1.0}});
 Check(Port.ports[0].Market.currentSupply[0]==11 && EconomyOverhaulCompat.Fx[0]==1.75 && EconomyOverhaulCompat.PreservedFxPressure,
       "a concurrent market update preserves both trades while the leader awaits its acknowledgement");
 Time.unscaledTime+=21;sync.Tick();
 Check(net.Sent.Count==1,"the leader does not publish an absolute snapshot of a pending trade");
 sync.OnEconomyState(new EconomyStateMsg{MarketRevision=4,AckSeq=authorityTrade.Seq,
     Ports=new[]{new MarketPort{Port=0,Supply=new[]{11f}}},HasFx=true,Rates=new[]{1.75,1.0,1.0,1.0}});
 Check(Port.ports[0].Market.currentSupply[0]==11 && EconomyOverhaulCompat.Fx[0]==1.75,
       "the leader applies the acknowledged trade exactly once");
 // The same pure packet decoder and production MarketSync execute against stub EO arrays.
 EconomyOverhaulCompat.CargoPressure[0]=99;
 sync.ReceiveDedicatedFxGrant(DedicatedFxGrant.Encode(3,0,new[]{4d,0d,0d,0d},new double[4]));
 Check(EconomyOverhaulCompat.CargoPressure[0]==99,"handoff ignores pressure from an older market revision");
 sync.ReceiveDedicatedFxGrant(DedicatedFxGrant.Encode(4,1,new[]{4d,0d,0d,0d},new double[4]));
 Check(EconomyOverhaulCompat.CargoPressure[0]==99,"handoff ignores pressure for a different FX day");
 var fxGrant=DedicatedFxGrant.Encode(4,0,new[]{4d,0d,0d,0d},new[]{0d,8d,0d,0d});
 sync.OnEconomyAuthorityChanged(true);
 sync.ReceiveDedicatedFxGrant(fxGrant);
 Check(EconomyOverhaulCompat.CargoPressure[0]==4 && EconomyOverhaulCompat.ShopPressure[1]==8,
       "promotion installs absolute server pressure instead of adding it to local queues");
 EconomyOverhaulCompat.CargoPressure[0]=5;Time.unscaledTime+=2;sync.Tick();
 Check(EconomyOverhaulCompat.CargoPressure[0]==5,"later market ticks do not replay a processed grant");
 SessionGateway.DedicatedEconomyAuthority=false;
 finance=new FinancedCargoSync();
 EconomyOverhaulCompat.Loans=Array.Empty<int>();
 finance.Receive(new FinancedCargoMsg{Enabled=true,InstanceIds=new[]{99}});
 net.Sent.Clear();
 SessionGateway.DedicatedEconomyAuthority=true;
 finance.OnEconomyAuthorityChanged(true);
 Check(finance.Blocks(item) && net.Sent.Count==0,"a promoted player preserves and protects a loan absent from native state");
 EconomyOverhaulCompat.Loans=new[]{100};finance.Tick(true);
 Check(((FinancedCargoMsg)net.Sent.Single()).InstanceIds.OrderBy(id=>id).SequenceEqual(new[]{99,100}),
       "the new finance snapshot includes both inherited and locally recorded loans");
 EconomyOverhaulCompat.Loans=new[]{99,100};finance.Tick(true);
 Check(!finance.Blocks(item),"native loan handling resumes once the inherited loan record is present");
 net.HostModFeatures |= ModFeatures.DedicatedFinancedCargo124;
 finance=new FinancedCargoSync();
 net.Sent.Clear();
 var local=new CargoLoanTerms{Id=99,Principal=10};
 EconomyOverhaulCompat.LocalTerms=local;
 EconomyOverhaulCompat.Loans=new[]{99};
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=1,WorldEpoch=1,InstanceIds=new[]{99}});
 finance.Tick(true);
 Check(finance.Blocks(item) && !finance.CanSettle(99) && net.Sent.Count==0,"a matching local row cannot spend foreign collateral");
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=2,WorldEpoch=1,InstanceIds=new[]{99},Owned=new[]{local}});
 Check(finance.CanSettle(99) && !finance.Blocks(item),"exact native owner row can settle");
 EconomyOverhaulCompat.LocalTerms.Principal++;
 Check(!finance.CanSettle(99) && finance.Blocks(item),"terms mismatch stays blocked");
 EconomyOverhaulCompat.LocalTerms=default;
 EconomyOverhaulCompat.Loans=Array.Empty<int>();finance.Tick(true);
 Check(net.Sent.Count==0 && finance.Blocks(item),"missing native row never implies settlement");
 EconomyOverhaulCompat.LocalTerms=local;
 var nativeRow=EconomyOverhaulCompat.TestCargo[99]=new EconomyOverhaulCompat.LoanRecord{id=99,loan=true};
 EconomyOverhaulCompat.CollectTest(new EconomyOverhaulCompat.LoanRecord{id=99,loan=true});
 Check(EconomyOverhaulCompat.NativeDebits==0,"refuse a stale object with the correct item ID");
 EconomyOverhaulCompat.CollectTest(nativeRow);EconomyOverhaulCompat.CollectTest(nativeRow);
 Check(EconomyOverhaulCompat.NativeDebits==1,"native settlement guard allows only one debit");
 finance.Tick(true); finance.Tick(true);
 Check(!finance.CanSettle(99) && ((FinancedCargoMsg)net.Sent.Single()).Closed.Single().Equals(local),"close once and block duplicate debit before ACK");
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=3,WorldEpoch=1});
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=2,WorldEpoch=1,InstanceIds=new[]{99},Owned=new[]{local}});
 Check(!finance.CanSettle(99) && !finance.Blocks(item),"stale ACK cannot reintroduce a loan");
 // An open may be sent just before losing authority. An owner-filtered
 // view with no row is not a close and must not edit EO's own loan state.
 finance=new FinancedCargoSync();
 net.Sent.Clear();
 nativeRow.loan=true;
 EconomyOverhaulCompat.Loans=new[]{99};
 EconomyOverhaulCompat.LocalTerms=local;
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=8,WorldEpoch=1});
 finance.Tick(true);
 Check(net.Sent.Count==0 && !finance.CanSettle(99), "restored local loan with no canonical record is not a new origination");
 Check(finance.TryBeginOrigination(1,out var noNewLoan), "capture native loans before a legitimate trade");
 noNewLoan.Complete();
 Check(net.Sent.Count==0, "preexisting native debt is not claimed during a loan action");
 EconomyOverhaulCompat.Loans=Array.Empty<int>();
 Check(finance.TryBeginOrigination(1,out var newLoan), "begin a fresh native origination");
 EconomyOverhaulCompat.Loans=new[]{99};
 newLoan.Complete();
 Check(((FinancedCargoMsg)net.Sent.Single()).Owned.Single().Equals(local) &&
    finance.Blocks(item), "unacknowledged open cannot settle");
 SessionGateway.DedicatedEconomyAuthority=false;
 finance.OnEconomyAuthorityChanged(false);
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=8,WorldEpoch=1});
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=9,WorldEpoch=1,InstanceIds=new[]{100}});
 Check(nativeRow.loan && finance.Blocks(item), "demotion and omitted owner terms never clear a pending EO loan");
 EconomyOverhaulCompat.Loans=Array.Empty<int>();
 EconomyOverhaulCompat.LocalTerms=default;
 net.Sent.Clear();
 SessionGateway.DedicatedEconomyAuthority=true;
 finance.OnEconomyAuthorityChanged(true);
 Check(finance.Blocks(item) && net.Sent.Count==0, "missing native row stays guarded across handoff but does not publish");
 EconomyOverhaulCompat.Loans=new[]{99};
 EconomyOverhaulCompat.LocalTerms=local;
 finance.Tick(true);
 var retried=(FinancedCargoMsg)net.Sent.Single();
 Check(retried.Revision==9 && retried.Owned.Single().Equals(local) && !finance.CanSettle(99),
    "re-election republishes exact original terms on the latest revision");
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=10,WorldEpoch=1,InstanceIds=new[]{99,100},Owned=new[]{local}});
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=10,WorldEpoch=1});
 Check(finance.CanSettle(99) && !finance.Blocks(item), "positive canonical acknowledgment survives conflicting equal revision");
 var oldDebits=EconomyOverhaulCompat.NativeDebits;
 EconomyOverhaulCompat.CollectTest(nativeRow);
 net.Sent.Clear(); finance.Tick(true);
 SessionGateway.DedicatedEconomyAuthority=false;
 finance.OnEconomyAuthorityChanged(false);
 SessionGateway.DedicatedEconomyAuthority=true;
 finance.OnEconomyAuthorityChanged(true);
 EconomyOverhaulCompat.CollectTest(nativeRow);
 Check(EconomyOverhaulCompat.NativeDebits==oldDebits+1 && net.Sent.Count==2 &&
    net.Sent.Cast<FinancedCargoMsg>().All(m=>m.Closed.Single().Equals(local) && m.Owned.Length==0),
    "pending close retries after handoff but the native debit occurs once");
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=11,WorldEpoch=1,InstanceIds=new[]{100}});
 EconomyOverhaulCompat.Loans=Array.Empty<int>();
 EconomyOverhaulCompat.LocalTerms=default;
 net.Sent.Clear(); finance.Tick(true);
 Check(!finance.Blocks(item) && net.Sent.Count==0, "canonical close releases pending evidence without repeating settlement");
 // Simulate a stale native row once the server has retired its collateral,
 // including promotion and a full reconnect with no in-memory history.
 EconomyOverhaulCompat.Loans=new[]{99};
 EconomyOverhaulCompat.LocalTerms=local;
 finance.OnEconomyAuthorityChanged(true);
 Check(net.Sent.Count==0, "authoritative removal cannot be resurrected during promotion");
 finance.Clear();
 finance.Receive(new FinancedCargoMsg{Enabled=true,Revision=11,WorldEpoch=1,InstanceIds=new[]{100}});
 finance.OnEconomyAuthorityChanged(true);
 Check(net.Sent.Count==0, "a reconnect cannot re-register restored stale native debt");
 finance.Clear();
 net.HostModFeatures &= ~ModFeatures.DedicatedFinancedCargo124;
 SessionGateway.AtomicCargoCredit=true;
 finance=new FinancedCargoSync();
 net.Sent.Clear();
 nativeRow.loan=true;
 Check(finance.Blocks(item), "atomic collateral is protected until the first server view");
 finance.Receive(new FinancedCargoMsg{Enabled=true,InstanceIds=new[]{99}});
 finance.Tick(true);
 Check(finance.Blocks(item) && net.Sent.Count==0 && nativeRow.loan,
    "atomic collateral view blocks even the current leader and never mutates native loans");
 finance.Receive(new FinancedCargoMsg{Enabled=true,InstanceIds=Array.Empty<int>()});
 Check(!finance.Blocks(item), "server settlement removes atomic collateral guard");
 finance.Clear();
 SessionGateway.AtomicCargoCredit=false;
 var shelfReplay=new ShelfPurchaseReplay();
 var shelfPos=new Vector3{x=12,y=2,z=20};
 shelfReplay.Record(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=45000},10f);
 shelfReplay.Record(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},25f);
 Check(shelfReplay.RemainingSeconds(3,shelfPos,40f)==15f,"an unloaded shelf keeps the original server deadline");
 Check(shelfReplay.RemainingSeconds(4,shelfPos,40f)==0f &&
       shelfReplay.RemainingSeconds(3,new Vector3{x=12.3f,y=2,z=20},40f)==0f,"replay only holds the matching shelf");
 Check(shelfReplay.RemainingSeconds(3,shelfPos,55f)==0f,"an expired shelf purchase permits restock");
 SessionGateway.IsDedicatedPlaying=false;
 var shopHostNet=new CoopNet{Role=Role.Host,State=LinkState.Connected};
 var shopHost=new ShopSync(shopHostNet);
 var shopClientNet=new CoopNet{Role=Role.Client,State=LinkState.Connected};
 var shopClient=new ShopSync(shopClientNet);
 SessionGateway.Current=shopHostNet;
 var shopPeer=new NetPeer();
 var spawner=new ShopItemSpawner{itemPrefab=new ShipItem{Save=new SaveablePrefab{prefabIndex=3}}};
 spawner.transform.position=shelfPos;
 // A retained Dedicated scene with an invalidated ID cannot restore Classic stock.
 var staleShop=new ShopSync(shopHostNet);
 var restoredClassic=typeof(ShopSync).GetField("_restoredClassicStock",BindingFlags.Instance|BindingFlags.NonPublic);
 CoopBehaviour.Instance=new CoopBehaviour{Net=shopHostNet,_loadedDedicatedWorldCopy=true};
 Check(staleShop.BeforeShelfUpdate(spawner) && !(bool)restoredClassic.GetValue(staleShop),
    "a detached Dedicated copy cannot restore stock through a stale Classic host carrier");
 CoopBehaviour.Instance._loadedDedicatedWorldCopy=false;
 CoopBehaviour.Instance._loadingDedicatedStagedWorld=true;
 Check(staleShop.BeforeShelfUpdate(spawner) && !(bool)restoredClassic.GetValue(staleShop),
    "Dedicated staging remains separated from Classic stock restoration");
 CoopBehaviour.Instance._loadingDedicatedStagedWorld=false;
 Check(staleShop.BeforeShelfUpdate(spawner) && (bool)restoredClassic.GetValue(staleShop),
    "explicit Classic host compatibility still restores stock outside a Dedicated scene");
 CoopBehaviour.Instance=null;
 int shopDay=GameState.day;
 Time.time=50; Time.realtimeSinceStartup=100;
 shopHost.OnShelfBought(3,shelfPos);
 var bought=new ShipItem{sold=true}; spawner.Stock(bought);
 Check(!shopHost.BeforeShelfUpdate(spawner) && !bought.Destroyed && spawner.Empty && spawner.Timer==120,
    "Classic buyer keeps the purchased object and holds the shelf without waiting for a relay");
 Time.time=140; Time.realtimeSinceStartup=300; GameState.day++;
 CoopBehaviour.Instance=new CoopBehaviour{Net=shopHostNet,_loadedDedicatedWorldCopy=true};
 shopHost.SendBaseline(shopPeer);
 CoopBehaviour.Instance._loadedDedicatedWorldCopy=false;
 CoopBehaviour.Instance._loadingDedicatedStagedWorld=true;
 shopHost.SendBaseline(shopPeer);
 Check(shopPeer.Sent.Count==0,"a real pending Classic sale cannot be sent from a detached or staging WorldServer copy");
 CoopBehaviour.Instance=null;
 shopHost.SendBaseline(shopPeer);
 var saleAt90=shopPeer.Sent.Cast<ShopTakenMsg>().Single();
 Check(saleAt90.RemainingMs==30000 && ((ShopTakenMsg)shopHostNet.Sent.Single()).RemainingMs==120000,
    "Classic join after 90 scaled seconds across midnight has 30 seconds left without changing the sale");
 Time.time=2; CoordSpace.Ready=false;
 SessionGateway.Current=shopClientNet;
 shopClient.OnShopTaken(saleAt90,shopPeer);
 Time.time=12; CoordSpace.Ready=true;
 var displayed=new ShipItem{Save=spawner.itemPrefab.Save}; var shopArea=new ShopArea();
 displayed.Display(shopArea,shelfPos); spawner.Stock(displayed);
 Check(!shopClient.BeforeShelfUpdate(spawner) && displayed.Destroyed && shopArea.itemsForSale.Count==0 && spawner.Empty && spawner.Timer==20,
    "Classic unloaded shelf removes a display created before the origin was ready");
 Time.realtimeSinceStartup+=400; Time.time=31.75f;
 Check(!shopClient.BeforeShelfUpdate(spawner) && spawner.Timer==0.25f,"Classic shelf still held after pause with 250 ms left");
 Time.time=32;
 Check(shopClient.BeforeShelfUpdate(spawner) && spawner.Empty && spawner.Timer==0,"Classic retry does not restart the native timer");
 Time.time=50;
 shopClient.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},shopPeer);
 Check(!shopClient.BeforeShelfUpdate(spawner) && spawner.Timer==30,"Classic holds an empty spawner");
 Time.time=81;
 var anotherShelf=new ShopItemSpawner{itemPrefab=spawner.itemPrefab};
 anotherShelf.transform.position=shelfPos;
 Check(shopClient.BeforeShelfUpdate(anotherShelf) && shopClient.BeforeShelfUpdate(spawner) && spawner.Timer==0,
    "a dormant Classic spawner will not restart the timer after another shelf prunes the expired replay");
 SessionGateway.Current=shopHostNet;
 Time.time=180; shopPeer.Sent.Clear(); shopHost.SendBaseline(shopPeer);
 Check(shopPeer.Sent.Count==0 && shopHost.BeforeShelfUpdate(spawner),"Classic join at 130 seconds cannot replay an expired sale");
 shopHost.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=1},shopPeer);
 Time.time=190; shopHost.SendBaseline(shopPeer);
 Check(shopPeer.Sent.Cast<ShopTakenMsg>().Single().RemainingMs==110000,"guest reports a new purchase, not the host deadline");
 // A duplicate during the same cooldown cannot extend the host deadline or its relay.
 shopHost.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos},shopPeer);
 Check(((ShopTakenMsg)shopHostNet.Sent.Last()).RemainingMs==110000,"a duplicate Classic report does not restart the host deadline");
 displayed=new ShipItem{Save=spawner.itemPrefab.Save}; shopArea=new ShopArea();
 displayed.Display(shopArea,shelfPos); spawner.Stock(displayed);
 UnityEngine.Object.Areas=new[]{shopArea};
 Time.time=200;
 shopHost.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos},shopPeer);
 UnityEngine.Object.Areas=Array.Empty<ShopArea>();
 Check(displayed.Destroyed && spawner.Empty && spawner.Timer==100,"the immediate loaded removal sets the native remainder before any spawner tick");
 Time.time=260;
 Check(!shopHost.BeforeShelfUpdate(spawner) && spawner.Timer==40,"the empty spawner mirrors the current Classic remaining time");
 shopHost.Clear(); shopPeer.Sent.Clear(); shopHost.SendBaseline(shopPeer);
 Check(shopPeer.Sent.Count==0 && shopHost.BeforeShelfUpdate(spawner),"Classic shelf replay is scoped to the session");
 Check(spawner.Timer==40 && !spawner.VanillaCanRestock(39) && spawner.VanillaCanRestock(1),
    "Classic host to Solo keeps the native remainder, not immediate stock or 120 extra seconds");
 spawner.itemPrefab.Save.prefabIndex=ModConsumable.FirstBox;
 shopHost.OnShopTaken(new ShopTakenMsg{PrefabIndex=ModConsumable.FirstBox,Pos=shelfPos,RemainingMs=2000},null);
 shopHost.SendBaseline(shopPeer);
 Check(!shopHost.BeforeShelfUpdate(spawner) && shopPeer.Sent.Count==0 && spawner.Timer==0,"managed stock does not enter the ordinary Classic baseline or native timer");
 Time.realtimeSinceStartup+=3;
 Check(shopHost.BeforeShelfUpdate(spawner),"managed stock still expires in real time during a Classic pause");
 GameState.day=shopDay;
 EconomyOverhaulCompat.Present=false;
 BetterTradeBookCompat.Ready=false;
 var tradeSync=ItemSync.Instance;
 tradeSync.IsClientSession=true;
 tradeSync.Sold.Clear();
 tradeSync.GameplayNativeRemovals.Clear();
 var rejectedGoods=new ShipItem{Save=new SaveablePrefab{instanceId=125,prefabIndex=12}};
 var selectedGoods=new ShipItem{Save=new SaveablePrefab{instanceId=126,prefabIndex=12},ThrowAfterDestroy=true};
 try{ItemPatches.DestroyWarehouseFixture(selectedGoods);}catch(InvalidOperationException){}
 Check(!rejectedGoods.Destroyed && selectedGoods.Destroyed && tradeSync.Sold.SequenceEqual(new[]{126}) &&
    tradeSync.GameplayNativeRemovals.SequenceEqual(new[]{selectedGoods}),
    "vanilla sale publishes only the native-selected crate even if a later call throws");
 var skippedGoods=new ShipItem{Save=new SaveablePrefab{instanceId=127,prefabIndex=12},SkipDestroy=true};
 ItemPatches.DestroyWarehouseFixture(skippedGoods);
 Check(!skippedGoods.Destroyed && tradeSync.Sold.SequenceEqual(new[]{126}) &&
    tradeSync.GameplayNativeRemovals.SequenceEqual(new[]{selectedGoods}),
    "vanilla sale never publishes a skipped native destruction");
 EconomyOverhaulCompat.Present=true;
 var modGoods=new ShipItem{Save=new SaveablePrefab{instanceId=129,prefabIndex=12},sold=true};
 ItemPatches.DestroyWarehouseFixture(modGoods);
 Check(modGoods.Destroyed && tradeSync.Sold.SequenceEqual(new[]{126}),"new warehouse hooks do not replace mod transaction capture");
 EconomyOverhaulCompat.Present=false;
 tradeSync.IsClientSession=false;
 SessionGateway.IsDedicatedPlaying=true;
 SessionGateway.Current=shopClientNet;
 shopClient=new ShopSync();
 spawner.itemPrefab.Save.prefabIndex=3;
 CoopBehaviour.Instance=new CoopBehaviour{Net=shopHostNet,_sessionIsDedicated=true};
 int legacyShelfSends=shopHostNet.Sent.Count;
 Time.realtimeSinceStartup=70;
 var serverShelfReceipt=new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000};
 staleShop.OnShopTaken(serverShelfReceipt,shopPeer);
 Check(serverShelfReceipt.RemainingMs==30000 && shopHostNet.Sent.Count==legacyShelfSends && !staleShop.BeforeShelfUpdate(spawner),
    "a playing WorldServer applies its shelf cooldown without restamping or relaying through Classic");
 CoopBehaviour.Instance=null;
 Time.realtimeSinceStartup=100;
 shopClient.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},null);
 Time.realtimeSinceStartup=127;
 shopClient.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=5000},null);
 Time.realtimeSinceStartup=130;
 Check(shopClient.BeforeShelfUpdate(spawner),"delayed ordinary Dedicated replay never extends an active cooldown");
 shopClient.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},null);
 Check(!shopClient.BeforeShelfUpdate(spawner),"a subsequent Dedicated sale after expiry starts a new cooldown");
 SessionGateway.SupportsShelfReservations=true;
 shopClient.Clear();
 var stacked=new Vector3{x=shelfPos.x,y=shelfPos.y+0.021f,z=shelfPos.z};
 shopClient.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=stacked,RemainingMs=30000},null);
 Check(shopClient.BeforeShelfUpdate(spawner),"a reserved shelf never removes the same prefab 2.1 cm below");
 shopClient.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},null);
 Check(!shopClient.BeforeShelfUpdate(spawner),"reserved shelf replay still holds the exact native spawner");
 SessionGateway.SupportsShelfReservations=false;
 spawner.itemPrefab.Save.prefabIndex=310;
 Time.realtimeSinceStartup=200;
 shopClient.OnShopTaken(new ShopTakenMsg{PrefabIndex=310,Pos=shelfPos,RemainingMs=30000},null);
 Time.realtimeSinceStartup=227;
 shopClient.OnShopTaken(new ShopTakenMsg{PrefabIndex=310,Pos=shelfPos,RemainingMs=5000},null);
 Time.realtimeSinceStartup=230;
 Check(!shopClient.BeforeShelfUpdate(spawner),"managed world-content stock retains its own replay policy");
 shopClient.Clear();
 SessionGateway.IsDedicatedPlaying=false;
 SessionGateway.IsDedicatedPlaying=false;SessionGateway.DedicatedEconomyAuthority=false;
 net=new CoopNet{Role=Role.Client};sync=new MarketSync(net);
 var missing=new Port();
 Port.ports=Enumerable.Range(0,33).Select(i=>i==2 ? missing : new Port{Market=new IslandMarket{currentSupply=new[]{0f}}}).ToArray();
 var full=new EconomyStateMsg{Ports=Enumerable.Range(0,33).Select(i=>new MarketPort{Port=(short)i,Supply=new[]{10f*(i+1)}}).ToArray()};
 Port.Lookups=0;EconomyOverhaulCompat.PriceRefreshes=0;sync.OnEconomyState(full);
 Check(Port.Lookups==33 && EconomyOverhaulCompat.PriceRefreshes==32,"first full snapshot resolves each port once and refreshes its existing markets");
 Time.unscaledTime+=20;Port.Lookups=0;sync.OnEconomyState(full);
 Check(Port.Lookups==1 && EconomyOverhaulCompat.PriceRefreshes==32,"identical full snapshot retries only the missing market and skips price refreshes");
 missing.Market=new IslandMarket{currentSupply=new[]{0f}};Time.unscaledTime+=.1f;
 sync.OnEconomyState(new EconomyStateMsg{Ports=new[]{new MarketPort{Port=2,Supply=new[]{31f}}}});
 sync.Tick();
 Check(missing.Market.currentSupply[0]==0,"late market respects the component lookup timer");
 Trade(sync,2,-2);
 var lateTrade=(EconomyDeltaMsg)net.Sent.Single();
 Check(lateTrade.Changes.Length==1 && lateTrade.Changes[0].Port==2 && lateTrade.Changes[0].Delta==-2,
       "trade can record stock in a newly available market before its retry");
 Time.unscaledTime++;sync.Tick();
 Check(missing.Market.currentSupply[0]==29 && EconomyOverhaulCompat.PriceRefreshes==33,
       "late market applies the latest stored stock with local trades before another packet");
 sync.OnEconomyState(new EconomyStateMsg{AckSeq=lateTrade.Seq,Ports=new[]{new MarketPort{Port=2,Supply=new[]{29f}}}});
 full.Ports[2].Supply[0]=29;
 Port.ports[0].Market.goodsSoftCapOverride=72;sync.OnEconomyState(full);
 Check(EconomyOverhaulCompat.PriceRefreshes==34,"capacity change invalidates matching market stock");
 GameState.day++;sync.OnEconomyState(full);
 Check(EconomyOverhaulCompat.PriceRefreshes==67,"new day refreshes reports even with unchanged stock");
 Port.ports[1].Market.currentSupply[0]=25;full.Ports[1].Supply[0]=25;sync.OnEconomyState(full);
 Check(EconomyOverhaulCompat.PriceRefreshes==68,"stock already applied locally invalidates an older price report");
 net.HostModFeatures=ModFeatures.None;full.Ports[0].Supply[0]=100;sync.OnEconomyState(full);
 Check(Port.ports[0].Market.currentSupply[0]==10,"guest ignores market state without a negotiated host feature");
 // Exercise the real network receive, promotion, deferred paint and publish paths.
 SessionGateway.IsDedicatedPlaying=true; SessionGateway.DedicatedEconomyAuthority=false;
 var clockNet=new CoopNet{Role=Role.Client,HostModFeatures=ModFeatures.SharedMarkets|ModFeatures.EoMarketContinuation124|ModFeatures.EconomyOverhaul};
 var clockSync=new MarketSync(clockNet);
 var late=new Port();Port.ports=new[]{late};
 CoopBehaviour.Instance=new CoopBehaviour{Net=clockNet};
 var book=new EconomyUI();
 Check(!EconomyOverhaulCompat.AllowLiveMarketTrade(book),"live warehouse trade cannot start before port stock exists");
 var originalFleetWorld=new object();EconomyOverhaulCompat.NativeFleetWorld=originalFleetWorld;
 var clocks=new EoMarketContinuation{Clocks=new[]{new EoMarketContinuation.Clock{Port=0}}};
 EconomyOverhaulCompat.Continuation=clocks;
 clockSync.OnEconomyState(new EconomyStateMsg{MarketRevision=5,Ports=new[]{new MarketPort{Port=0,Supply=new[]{8f}}},
     NativeContinuation=clocks,HasFx=true,FxDay=4,Rates=new[]{1d,2d,3d,4d},HasDemand=true,Events=Array.Empty<MarketEvent>()});
 SessionGateway.DedicatedEconomyAuthority=true;clockSync.OnEconomyAuthorityChanged(true);
 clockSync.Tick();
 Check(clockSync.PauseNativeMarketProgress && clockNet.Sent.Count==0,"promoted leader waits for actual IslandMarket stock");
 late.Market=new IslandMarket{currentSupply=new[]{1f,2f}};Time.unscaledTime+=2;clockSync.Tick();
 Check(clockSync.PauseNativeMarketProgress && late.Market.currentSupply[0]==1f,"incompatible stock shape cannot unblock clocks");
 late.Market.currentSupply=new[]{1f};Time.unscaledTime+=2;clockSync.Tick();
 Check(!clockSync.PauseNativeMarketProgress && late.Market.currentSupply[0]==8f,"deferred stock applied before production resumes");
 book.SelectedMarket=late.Market;
 Check(EconomyOverhaulCompat.AllowLiveMarketTrade(book),"live warehouse trade resumes once the selected market has canonical stock");
 CoopBehaviour.Instance=null;
 Check(clockSync.HasAppliedNativeContinuationTo(originalFleetWorld) && !clockSync.HasAppliedNativeContinuationTo(new object()),
       "a fleet seed cannot inherit market continuity from a different native world instance");
 late.Market.currentSupply=new[]{1f};
 Check(!clockSync.CanAdvanceLiveMarket(late.Market) && clockSync.PauseNativeMarketProgress,
    "a replacement stock array cannot advance the native clock");
 Time.unscaledTime+=2;clockSync.Tick();
 Check(clockSync.CanAdvanceLiveMarket(late.Market) && !clockSync.PauseNativeMarketProgress && late.Market.currentSupply[0]==8f,
    "replacement stock is repainted before the next simulation");
 EconomyOverhaulCompat.WaitingForFleet=true;
 Check(clockSync.PauseNativeMarketProgress,"promoted leader waits for the fleet seed even after stock is painted");
 EconomyOverhaulCompat.WaitingForFleet=false;
 EconomyOverhaulCompat.BoundMarketSettingsReady=false;
 Check(clockSync.PauseNativeMarketProgress,"config changes suspend an active native lease");
 EconomyOverhaulCompat.BoundMarketSettingsReady=true;
 clockNet.Sent.Clear();EconomyOverhaulCompat.NativeFxDay=5;
 clockSync.OnEconomyState(new EconomyStateMsg{MarketRevision=6,HasFx=true,FxDay=4,Rates=new[]{1d,2d,3d,4d}});
 Time.unscaledTime+=22;clockSync.Tick();
 Check(clockNet.Sent.OfType<EconomyStateMsg>().Any(m=>m.MarketRevision==6 && m.FxDay==5 && m.HasFx && m.NativeContinuation!=null && m.NativeFleet!=null),
    "leader publishes the settled day despite a late previous-day ACK");
 EconomyOverhaulCompat.FleetWriter=true;
 late.Market.currentSupply[0]=13f;
 clockSync.OnEconomyState(new EconomyStateMsg{MarketRevision=7,Ports=new[]{new MarketPort{Port=0,Supply=new[]{8f}}},
     NativeContinuation=clocks,HasFx=true,FxDay=5,Rates=new[]{1d,2d,3d,4d},HasDemand=true,Events=Array.Empty<MarketEvent>()});
 Check(late.Market.currentSupply[0]==13f,"a paired ACK cannot repaint stock over a newer native arrival");
 clockSync.OnEconomyState(new EconomyStateMsg{MarketRevision=8,Ports=new[]{new MarketPort{Port=0,Supply=new[]{6f}}}});
 Check(late.Market.currentSupply[0]==11f,"remote purchase applies once without dropping an unpublished native delivery");
 EconomyOverhaulCompat.FleetWriter=false;
 var seedNet=new CoopNet{Role=Role.Client,HostModFeatures=clockNet.HostModFeatures};
 var seedSync=new MarketSync();
 Port.ports=new[]{late,new Port()};
 clocks.Clocks=new[]{new EoMarketContinuation.Clock{Port=0},new EoMarketContinuation.Clock{Port=1}};
 Time.unscaledTime+=2;seedSync.Tick();
 Check(seedNet.Sent.Count==0,"a missing initial port cannot publish an orphan clock");
 Port.ports[1].Market=new IslandMarket{currentSupply=new[]{2f}};
 Time.unscaledTime+=2;seedSync.Tick();Time.unscaledTime+=2;seedSync.Tick();
 Check(seedNet.Sent.OfType<EconomyStateMsg>().Count(m=>m.Ports.Length==2)==2,
    "initial stock is retried in full until the server confirms the snapshot");
 EconomyOverhaulCompat.FleetWriter=true;
 seedSync.OnEconomyState(new EconomyStateMsg{MarketRevision=1,Ports=new[]{new MarketPort{Port=0,Supply=new[]{11f}}},
     NativeContinuation=clocks,HasFx=true,FxDay=5,Rates=new[]{1d,2d,3d,4d},HasDemand=true,Events=Array.Empty<MarketEvent>()});
 Check(seedSync.CanAdvanceLiveMarket(late.Market),"newly seeded stock stays bound when paired ACK skips repaint");
 EconomyOverhaulCompat.FleetWriter=false;
 EconomyOverhaulCompat.Continuation=null;SessionGateway.IsDedicatedPlaying=false;SessionGateway.DedicatedEconomyAuthority=false;
 var boatNet=new CoopNet{Role=Role.Client};var boats=new BoatSync(boatNet,boatNet.Clock);
 var save=new SaveableObject{extraSetting=true};var root=new Transform{Purchase=new PurchasableBoat{Save=save}};BoatLocator.Boat=root;
 var pose=new BoatStateMsg{BoatIndex=10,NetId=12,Tick=1};boats.OnBoatState(pose,null);
 Check(boats.Tracked==1,"owned hull enters the client pose stream");
 save.extraSetting=false;boats.ReleaseBoat(root);boats.OnBoatState(pose,null);pose.Tick=2;boats.OnBoatState(pose,null);
 Check(boats.Tracked==0,"two late production BoatState callbacks cannot recapture released hull");
 save.extraSetting=true;pose.Tick=3;boats.OnBoatState(pose,null);
 Check(boats.Tracked==1,"repurchased hull accepts production BoatState again");
 boats.ReleaseBoat(root);root.Purchase=null;boats.OnBoatState(pose,null);
 Check(boats.Tracked==1,"non-purchasable mod hull remains eligible for host poses");
 boats.ReleaseBoat(root);boats.Scoped.PendingScopedBoat=10;pose.Tick=4;boats.OnBoatState(pose,null);
 Check(boats.Tracked==0,"scoped staging blocks a late near pose from recreating its remote stream");
 boats.Scoped.PendingScopedBoat=0;pose.Tick=5;boats.OnBoatState(pose,null);
 Check(boats.Tracked==1,"when no scoped staging is pending the legacy receive path remains available");
 Console.WriteLine("Compatibility logic: "+passed+" passed (stub game/transport; Unity acceptance remains open)");
 }
}
'@
$sources = @('Net/Messages/DedicatedFxGrant.cs', 'Net/Messages/DedicatedDemand.cs', 'Sync/Economy/MarketQuoteBuilder.cs', 'Sync/Economy/ClassicEconomyReputation.cs', 'Sync/Economy/MarketSync.cs', 'Sync/Economy/FinancedCargoSync.cs', 'Sync/Economy/OfficeStateSync.cs', 'Sync/Economy/ShelfPurchaseReplay.cs','Net/Messages/NativeShelfGeometry.cs') | ForEach-Object {
    [regex]::Replace((Get-Content (Join-Path $repo $_) -Raw), '(?m)^using [^\r\n]+;\r?\n', '')
}
# Execute the actual finance entry guards, without loading native Unity objects.
$compat = Get-Content (Join-Path $repo 'Sync/Compat/EconomyOverhaulCompat.cs') -Raw
function Get-ProductionMethod([string]$source, [string]$signature) {
    $start = $source.IndexOf($signature, [StringComparison]::Ordinal)
    if ($start -lt 0) { throw "Missing production guard: $signature" }
    $brace = $source.IndexOf('{', $start)
    $depth = 1; $end = $brace + 1
    while ($depth -gt 0 -and $end -lt $source.Length) {
        if ($source[$end] -eq '{') { $depth++ }
        if ($source[$end] -eq '}') { $depth-- }
        $end++
    }
    $source.Substring($start, $end - $start)
}
$shop = Get-Content (Join-Path $repo 'Sync/Economy/ShopSync.cs') -Raw
$sources += 'namespace SailwindCoop.Sync {' + (Get-ProductionMethod $shop 'public sealed class ShopSync') + '}'
$coop = Get-Content (Join-Path $repo 'Runtime/CoopBehaviour.cs') -Raw
$shelfScope = [regex]::Match($coop, 'internal bool HasDedicatedSceneOrTransition\s*=>[^;]+;')
if (!$shelfScope.Success) { throw 'Missing production shelf scope classifier' }
$sources += 'namespace SailwindCoop.Runtime { internal sealed partial class CoopBehaviour {' + $shelfScope.Value + '}}'
$guards = foreach ($signature in @('private static bool RefuseFinancedUnseal(', 'private static bool RefuseFinancedSacrifice(', 'private static void RefuseFinancedSale(', 'private static bool RefuseFinancedUse(', 'private static bool TradeBegin(', 'internal static void OnGuestWorldLoaded(', 'internal static void ClearSettledLoans(')) {
    Get-ProductionMethod $compat $signature
}
$batch = Get-Content (Join-Path $repo 'Sync/Compat/EconomyOverhaulCompat.Classic.cs') -Raw
$guards += Get-ProductionMethod $batch 'internal static bool ClassicOrderMatches('
$guards += Get-ProductionMethod $batch 'internal static float ClassicStockStep('
$financeSource = Get-Content (Join-Path $repo 'Sync/Compat/EconomyOverhaulCompat.Finance.cs') -Raw
foreach ($signature in @('private static bool AllowLoanDebit(', 'private static bool BeforeLoanClose(', 'private static void AfterLoanClose(')) {
    $guards += Get-ProductionMethod $financeSource $signature
}
$guards += Get-ProductionMethod $batch 'internal static bool TryClassicFeeLevel('
$pilotCompat = Get-Content (Join-Path $repo 'Sync/Compat/EconomyOverhaulCompat.CargoPilot.cs') -Raw
$guards += Get-ProductionMethod $pilotCompat 'internal static bool AllowLiveMarketTrade('
$tradePatches = Get-Content (Join-Path $repo 'Sync/Economy/AuthoritativeCargoTradePatches.cs') -Raw
$sources += 'namespace SailwindCoop.Sync { internal static partial class AuthoritativeCargoTradePatches {' +
    (Get-ProductionMethod $tradePatches 'private static bool AllowFallbackTrade(') + '}}'
$cargoQueue = Get-Content (Join-Path $repo 'Sync/Items/ItemSync.CargoTrades.cs') -Raw
$cargoQueueSource = 'namespace SailwindCoop.Sync { public partial class ItemSync {' +
    (Get-ProductionMethod $cargoQueue 'internal static bool CanDispatchCargoTrade(') + '}}'
$guardSource = 'namespace SailwindCoop.Sync { internal static partial class EconomyOverhaulCompat {' + ($guards -join "`n") + '}}'
$boat = Get-Content (Join-Path $repo 'Sync/Boats/BoatSync.cs') -Raw
$scopedNearGuard = @($boat -split "\r?\n" | Where-Object { $_ -match '^\s*private bool HoldsScopedNearBoat\(' })
if ($scopedNearGuard.Count -ne 1) { throw 'Missing production scoped near-pose guard' }
$boatSource = 'namespace SailwindCoop.Sync { public sealed partial class BoatSync {' + ($scopedNearGuard -join "`n") + (Get-ProductionMethod $boat 'public void OnBoatState(') + (Get-ProductionMethod $boat 'public void ReleaseBoat(') + '}}'
$items = Get-Content (Join-Path $repo 'Sync/Items/ItemPatches.cs') -Raw
# Keep this harness on the actual warehouse code without compiling unrelated
# Harmony/Unity IL hooks. RuntimeSmoke validates the native eviction binding.
$warehouseDeclarations = @($items -split "\r?\n" | Where-Object {
    $_ -match '^\s*(private static bool UsesModWarehouseHooks\s*=>|\[ThreadStatic\] private static WarehouseSale _warehouseSale;\s*$)'
})
if ($warehouseDeclarations.Count -ne 2) { throw 'Missing production warehouse declarations' }
$warehouse = foreach ($signature in @('private sealed class WarehouseSale', 'private static void DestroyWarehouseSale(',
        'private static void PostWarehouseDestroy(')) {
    Get-ProductionMethod $items $signature
}
$itemSource = 'namespace SailwindCoop.Sync { public static partial class ItemPatches {' +
    (Get-ProductionMethod $items 'private static bool PreUnseal(') + ($warehouseDeclarations -join "`n") +
    ($warehouse -join "`n") + @'
    private static bool _nativeItemRangeEvictionBound;
    [ThreadStatic] private static ShipItem _nativeRangeEvictionItem;
    public static void DestroyWarehouseFixture(ShipItem item)=>DestroyWarehouseSale(item);
    public static void CompleteWarehouseFixture(ShipItem item,bool ran)=>PostWarehouseDestroy(item,ran,null);
    }}
'@
Add-Type -TypeDefinition ($stub + ($sources -join "`n") + $guardSource + $cargoQueueSource + $boatSource + $itemSource) -IgnoreWarnings -WarningAction SilentlyContinue
[CompatChecks]::Run()
