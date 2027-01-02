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
 public struct Vector3 { public float x,y,z; public static Vector3 zero=>default; public static float Distance(Vector3 a,Vector3 b)=>(float)Math.Sqrt((a-b).sqrMagnitude); public float sqrMagnitude => x*x+y*y+z*z; public static Vector3 operator -(Vector3 a, Vector3 b) => new Vector3 { x=a.x-b.x, y=a.y-b.y, z=a.z-b.z }; public static Vector3 operator *(Vector3 a,float rate)=>new Vector3{x=a.x*rate,y=a.y*rate,z=a.z*rate}; }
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
public class Port { public int portIndex; public static Port[] ports; public static int Lookups; public IslandMarket Market; public T GetComponent<T>() where T:class { Lookups++; return Market as T; } }
public class PrefabsDirectory { public static PrefabsDirectory instance=new PrefabsDirectory(); public Good GetGood(int i)=>new Good{requiredRepLevel=i==2?1:0,uniqueOriginPort=i==3?9:-1}; public static int ItemToGoodIndex(int prefab)=>prefab-170; }
public class Mission { public Port originPort; public ShipItem goodPrefab; public int goodCount; }
public class IslandMissionOffice { public Port Owner; private int[] goodsInWarehouse; private int slot; public int Slot=>slot; public int[] GetData()=>goodsInWarehouse; public void LoadData(int[] d){goodsInWarehouse=d;} public Port GetPort()=>Owner; }
public static class AccessTools { public static FieldInfo Field(Type t,string n)=>t.GetField(n,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public); }
public enum Currency { Local }
public class IslandMarket {
 public float[] production=new float[0]; public IslandMissionOffice Office; public T GetComponent<T>() where T:class=>Office as T;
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
  // The actual chop guard returns from the original body after the prefix phase.
  if (ItemOperationCapture.IsUncommittedLocalChopSource(this)) { ItemPatches.CompleteWarehouseFixture(this,true); return; }
  Destroyed=true; Save.instanceId=0;
  ItemPatches.CompleteWarehouseFixture(this,true);
  if (ThrowAfterDestroy) throw new InvalidOperationException("fixture UI failed after native destruction");
 }
 public SaveablePrefab Save; public T GetComponent<T>() where T:class => Save as T; }
public class ShipItemCrate : ShipItem {}
public class Good { public int requiredRepLevel,uniqueOriginPort=-1; public ShipItem Item; public T GetComponent<T>() where T:class => Item as T ?? this as T; }
public static class ShipItemRegistry { public static IEnumerable<ShipItem> Active()=>new ShipItem[0]; }
public class SaveablePrefab { public int instanceId,prefabIndex; }
public static class GameState { public static object modData; public static bool playing=true, currentlyLoading; public static int day=5; }
public static class PlayerGold { public static int[] currency = new int[4]; }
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
 public enum LinkRole { Leader,Follower } public enum StubState { Connected,Disconnected }
 [Flags] public enum ModFeatures { None=0,EconomyOverhaul=1,SharedMarkets=2,BetterTradeBook=4,VirtualCrewTrade=8,DedicatedFinancedCargo124=16,EoMarketContinuation124=32 }
 public class LinkStub {
 public static bool LeadsBubble(LinkStub net)=>net!=null && net.State==StubState.Connected && net.Role==LinkRole.Leader;
 public LinkStub(){SessionGateway.Current=this;}
 public class ClockStub { public long LocalTick=1000; public double LocalTimeMs=1000.0; public double OffsetMs; } public ClockStub Clock=new ClockStub();
 public LinkRole Role; public StubState State; public List<object> Sent=new List<object>();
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
 public struct MissionEntry { public int OriginPort; }
 public class MarketQuotesMsg { public ulong MarketRevision; public short Port; public byte CurrencyIndex; public int[] Buy,Sell; }
 public class TradeBookQuotesMsg : MarketQuotesMsg { public byte LocalCurrency; public bool AllowsConversion; public int[] Available; }
 public sealed class EoMarketContinuation { public struct Clock {public short Port;} public Clock[] Clocks=Array.Empty<Clock>(); public bool IsValid(EconomyStateMsg message)=>message!=null; }
 public class ClassicCargoEntry { }
 public class NetDataWriter { public void Put(short v){} public void Put(ushort v){} }
 public class NetDataReader { public int AvailableBytes; public short GetShort()=>0; public ushort GetUShort()=>0; }
 public class EconomyStateMsg { public const int MaxPorts=512; public MissionOffice[] Offices; public ClassicCargoEntry[] ClassicCargo; public byte[] ClassicFeeLevels; public object NativeFleet; public EoMarketContinuation NativeContinuation; public const int MaxGoods=1024; public uint AckSeq; public ulong MarketRevision; public bool VanillaStock; public MarketPort[] Ports=new MarketPort[0]; public bool HasFx,HasDemand; public int FxDay; public double[] Rates=new double[0],Basis=new double[0],Smooth=new double[0],Closes=new double[0]; public MarketEvent[] Events; }
 public class EconomyDeltaMsg { public MissionOfficeTake[] Takes=new MissionOfficeTake[0]; public uint Seq; public MarketChange[] Changes=new MarketChange[0]; public double[] Cargo=new double[0],Shops=new double[0],Rates=new double[0]; }
 internal static class CargoTxWire { internal const int NativeLimit=20; }
 public struct CargoLoanTerms { public int Id, Principal; public bool Valid=>Id>0 && Principal>0; }
 public class FinancedCargoMsg { public const int Limit=1024; public bool Enabled; public int[] InstanceIds=new int[0]; public ulong Revision,WorldEpoch; public CargoLoanTerms[] Owned=new CargoLoanTerms[0], Closed=new CargoLoanTerms[0]; }
 public class OfficeStateMsg { public const int MaxBytes=65536; public byte[] Data; }
 public class ShopTakenMsg { public const int RespawnMs=120000; public int PrefabIndex,RemainingMs=RespawnMs; public Vector3 Pos; }
 public class BoatStateMsg { public ushort BoatIndex; public uint NetId; public long Tick; public Vector3 RealPos,RealVel; public float MotionRate=1f; public Quaternion Rot; public short SimWaveYmm; public static float DecodeSimWaveY(short mm)=>mm*0.001f; }
}
namespace SailwindCoop.Sync {
 // This fixture covers market/finance and ordinary office snapshot mirroring.
 // Tools/OfficeCompatSmoke exercises the real office wage receipt lifecycle.
 public sealed partial class OfficeStateSync {
  private bool OfficeWagesPending => false;
  private void TickWageReceipts() {}
  private void ClearWagePreview() {}
  private void ClearDeferred() {}
  private void ClearWageReceipts() {}
 }
 internal static class CoordSpace { internal static bool Ready=true; public static Vector3 LocalToReal(Vector3 p)=>p; }
 internal static class ModConsumable { public const int FirstBox=300,FirstUnit=304,RestockMs=120000; }
 internal static class ModApi { internal static class ModApiRuntime {
  public static int WorldContentBoxCapacity(int prefab)=>prefab==310?8:0;
 }}
 public partial class ItemSync {
  public static bool HasConsumableTemplate(int prefab)=>prefab==ModConsumable.FirstBox||prefab==310;
  public bool IsClientSession;
  public readonly List<int> Sold=new List<int>();
  public readonly List<ShipItem> GameplayNativeRemovals=new List<ShipItem>();
  internal void ObserveDestroyedStoveFuel(List<ShipItem> fuel)
  { if (fuel != null) throw new InvalidOperationException("Warehouse fixture has no stove fuel"); }
  internal void ObserveCompletedItemDestruction(ShipItem item, bool rangeEviction, bool localCachePack, bool hookBound, bool gameplayRemoval, bool hasEvictionPos, Vector3 evictionPos)
  { if (gameplayRemoval && !rangeEviction) GameplayNativeRemovals.Add(item); }
  public readonly HashSet<ShipItem> Marked=new HashSet<ShipItem>();
  public readonly List<bool> Authored=new List<bool>();
  internal bool AwaitsServerItem(ShipItem item)=>false;
  internal void MarkWalletTrade(ShipItem item,bool sale)=>Marked.Add(item);
  public int RemappedId;
  public void NotifyClientAuthored(ShipItem item){
   Authored.Add(Marked.Contains(item));
   if(RemappedId!=0){item.Save.instanceId=RemappedId;RemappedId=0;}
  }
  public void NotifySold(ShipItem item,int id,int prefab,bool saveTradeSale=true,bool flushLeader=true){Sold.Add(id);}
  public void FlushLeaderSales(){}
  public void FlushTradeSales(){}
 }
 public static class SessionGateway {
  public static bool IsDedicatedActive=>IsDedicatedPlaying;
  // Each test endpoint starts in its own simulated process. Switch Current when
  // exercising a previously created endpoint in this single-process fixture.
  public static LinkStub Current;
  public static bool IsGameplayConnected()=>IsConnected()||IsDedicatedPlaying;
  public static bool SupportsShelfReservations, SupportsTradeBookQuotes, SupportsVanillaWarehouseStockFence, IsDedicatedPlaying, AtomicCargoCredit;
  public static bool DedicatedEconomyAuthority;
  public static bool IsDedicatedCatchingUp => false;
  public static bool IsConnected() => Current != null && Current.State == StubState.Connected;
  public static bool IsEconomyAuthority() => IsDedicatedPlaying ? DedicatedEconomyAuthority : LinkStub.LeadsBubble(Current);
  public static bool IsBubbleLeader() => LinkStub.LeadsBubble(Current);
  public static bool CanReceiveModState() => IsDedicatedPlaying || (IsConnected() && Current.Role == LinkRole.Follower);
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
 private LinkStub _net; private readonly LinkStub.ClockStub _clock;private HashSet<ushort> _warnedUnknown=new HashSet<ushort>();
 private Dictionary<ushort,ClientBoat> _clientBoats=new Dictionary<ushort,ClientBoat>();
 public BoatSync(LinkStub net, LinkStub.ClockStub clock){_net=net;_clock=clock;} private bool ShouldSlaveBoat(ushort id)=>_net.Role==LinkRole.Follower; private bool InWorld()=>true;public int Tracked=>_clientBoats.Count;public float SourceRate(ushort id)=>_clientBoats[id].Net.LastRate;
 public class PoseSpy { public float LastRate; public void Observe(long a,double b,double c){} public void ObserveIdle(long a,double b,double c){} public void Push(long a,Vector3 b,Quaternion c,Vector3 d,float rate){LastRate=rate;} public void Push(long a,float b){} }
 public struct RemotePoseStub { public void Receive(long tick){} }
 public class ClientBoat { public Transform Boat;public PoseSpy Playback=new PoseSpy(),Net=new PoseSpy(),Waves=new PoseSpy();public RemotePoseStub RemotePose;public Vector3 LastRecvPos;public Quaternion LastRecvRot;public long LastRecvTick;public bool HaveRecvPose; }
 private ClientBoat EnsureClientBoat(ushort id,uint netId,Transform boat){ClientBoat c;if(!_clientBoats.TryGetValue(id,out c))_clientBoats[id]=c=new ClientBoat{Boat=boat};return c;}
 private void RestoreClientBoat(ClientBoat c){}
 }
 public class TradePurchaseMsg { public TradeMarketEffect[] Market=new TradeMarketEffect[0]; public EconomyDeltaMsg Overhaul; public int[] PersonalWallet=new int[0],SharedWallet=new int[0]; }
 internal static class BetterTradeBookCompat { internal static bool Ready,Present; }
 // Fixtures outside a Dedicated session do not negotiate the Dedicated cargo pilot.
 internal static partial class AuthoritativeCargoTradePatches {
  internal static bool RequiresAuthoritativeCargo;
  internal static string LastNotice;
  private static void Notify(string message)=>LastNotice=message;
  internal static IslandMarket ReadSelectedMarket(EconomyUI ui)=>ui?.SelectedMarket;
  internal static bool TryFallbackTrade(EconomyUI ui)=>AllowFallbackTrade(ui);
 }
 internal static class InteractionContext { internal static bool Suppressed; internal static bool HasInput=>false; }
 // Native chop itself is exercised by RuntimeSmoke. In this warehouse-only fixture
 // model an active veto on one exact source; ordinary sales have no chop scope.
 internal static class ItemOperationCapture {
  internal static ShipItem UncommittedLocalChopSource;
  internal static bool IsUncommittedLocalChopSource(ShipItem item)=>item!=null && ReferenceEquals(item,UncommittedLocalChopSource);
 }
 internal static class DedicatedCargoTradeModule { internal static bool PayoffModifier; }
}
namespace SailwindCoop.Runtime {
 internal sealed partial class CoopBehaviour {
  internal static void Notice(string text)=>throw new Exception(text);
  internal static CoopBehaviour Instance;
  internal LinkStub Net;
  internal EnvStub Env;
  internal sealed class EnvStub { internal float LeaderPhysicsRate=1f; }
  internal bool _sessionIsDedicated, IsDedicatedWorldContext, _loadedDedicatedWorldCopy,
    _loadingDedicatedStagedWorld, _dedicatedSlotSaved, _discardDedicatedWorldOnLoadEnd;
  internal DedicatedCargoPilotStub Dedicated;
  internal sealed class DedicatedCargoPilotStub {
   internal bool SupportsAtomicMissionOffice;
   internal ulong SessionId, WorldEpoch;
   internal bool SupportsCargoPriceGrid, SupportsNativeCargoQuotes, SupportsCreditPayoff;
   internal CargoTradeStub CargoTrade;
   internal bool HasNativeShelfCooldown => false;
   internal bool NativeShelfIsCooling(int prefabIndex, Vector3 realPos) => throw new InvalidOperationException("The market fixture does not negotiate native shelf cooldowns");
   internal void CancelShelfPanel() {}
   internal bool PlayerMoveHoldsBoat(ushort index) => false;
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
 internal static class MissionPatches {
  internal static int Refreshes;
  internal static int OpenPortBoardOrigin()=>0;
  internal static bool RefreshOpenPortBoard(MissionEntry accepted,bool personalReceipt=true,Func<bool> journalStillCurrent=null){
   if(accepted.OriginPort!=0||personalReceipt||journalStillCurrent?.Invoke()!=true)throw new Exception("Invalid mission board refresh");
   Refreshes++;
   return true;
  }
 }
 public static class ItemOwnership {
    public static bool Allowed(Good item) => true;
    public static bool CanUseLocal(object item, string deny = null) => true;
    public static void MarkPurchase(ShipItem item) {}
 }
 public partial class ItemSync { public static ItemSync Instance=new ItemSync();public int Forwarded;public bool ForwardUnseal(ShipItemCrate item){Forwarded++;return true;} public IReadOnlyList<TradePurchaseMsg> PendingCargoTradeBatches => Array.Empty<TradePurchaseMsg>(); public bool OverlayCargoTrade(TradePurchaseMsg e)=>false; }
 public static partial class ItemPatches { private static void WarnPatch(string s){throw new Exception(s);}public static bool Forward(ShipItemCrate item,bool run)=>PreUnseal(item,run); }
 internal static class CargoTradeCapture { public static bool Active=>false; }
 internal static class WalletDeltaMsg { internal const int MaxTradeItems=256; }
 internal sealed partial class WalletSync {
  internal static WalletSync Instance=new WalletSync();
  internal readonly HeldTrades<ShipItem> _held=new HeldTrades<ShipItem>();
  private int[] _dedicatedBaseline;
  private bool _dedicatedShared;
  private const double Now=0;
  private static void ReversePersonalCargoTrade(int[] delta)=>throw new Exception("unexpected rollback");
 }
 internal static partial class MarketPatches {
  [ThreadStatic] private static VanillaTrade _active;
  internal static void StartFixture(bool sale) => _active=new VanillaTrade{Sale=sale,Wallet=(int[])PlayerGold.currency.Clone()};
  internal static void EndFixture()=>EndVanillaTrade(null,_active);
 }
 internal static partial class EconomyOverhaulCompat {
 private static bool IsClient=>true;
 private static bool IsBubbleFollower=>true;
 private static string HostOnlyText="host", FinancedText="finance";
 private static void Notify(string s){} private static void Fault(string s,Exception e){throw new Exception(s,e);}
 private const int TradeLoan=1,TradeSell=2; private static bool _inTrade,_tradeSelling,_tradeSyncItems; private static HashSet<int> _tradeIds; private static int[] _tradeWallet;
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
 public static void RefreshCouncil(){}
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
 static MarketSync Client(out LinkStub net){
 Time.unscaledTime=0; Port.ports=new[]{new Port{Market=new IslandMarket{currentSupply=new float[]{10}}},new Port{Market=new IslandMarket{currentSupply=new float[]{20}}}};
 net=new LinkStub{Role=LinkRole.Follower}; var sync=new MarketSync();
 sync.OnEconomyState(new EconomyStateMsg{Ports=new[]{new MarketPort{Port=0,Supply=new float[]{10}},new MarketPort{Port=1,Supply=new float[]{20}}},HasFx=true,Rates=new double[]{1,2,3,4},Basis=new double[]{1,2,3,4},Smooth=new double[]{1,2,3,4}});
 return sync;
 }
 static void Trade(MarketSync sync,int port,float delta){sync.BeginTrade();Port.ports[port].Market.currentSupply[0]+=delta;sync.EndTrade();}
 static MarketSync OfficeWorld(bool leader,out LinkStub net,out IslandMissionOffice office){
  Time.unscaledTime=0;EconomyUI.instance=null;CurrencyMarket.instance=null;ItemSync.Instance=null;
  var port=new Port{portIndex=0};office=new IslandMissionOffice{Owner=port};office.LoadData(new int[4]);
  port.Market=new IslandMarket{currentSupply=new[]{0f,5f,5f,5f},production=new[]{0f,3f,2f,1f},supplyPurchaseLimit=1,Office=office};Port.ports=new[]{port};
  SessionGateway.IsDedicatedPlaying=true;SessionGateway.DedicatedEconomyAuthority=leader;
  net=new LinkStub{Role=leader?LinkRole.Leader:LinkRole.Follower,State=StubState.Connected};SessionGateway.Current=net;return new MarketSync();
 }
 static EconomyStateMsg Shelf(ulong revision,params MissionOffice[] offices)=>new EconomyStateMsg{VanillaStock=true,MarketRevision=revision,
  Ports=new[]{new MarketPort{Port=0,Bonus=float.NaN,Supply=new[]{0f,5f,5f,5f}}},Offices=offices};
 static MissionOffice Row(int slot,params int[] goods)=>new MissionOffice{Port=0,Slot=slot,Goods=goods};
 static void MissionOffices(){
  bool eo=EconomyOverhaulCompat.MarketsOn;EconomyOverhaulCompat.MarketsOn=false;
  LinkStub net;IslandMissionOffice office;var sync=OfficeWorld(true,out net,out office);
  Check(sync.CanAdvanceOffice(office),"without news from the server the office runs as in the game");
  sync.OnEconomyState(Shelf(1));
  Check(!sync.CanAdvanceOffice(office),"an unrecorded office waits instead of taking the shared stock");
  Time.unscaledTime=2;net.Sent.Clear();sync.Tick();
  var sent=net.Sent.OfType<EconomyStateMsg>().Single();
  Check(sent.Offices.Single().Goods.All(g=>g==1||g==2) && sent.Offices[0].Goods[0]==1 && sent.Offices[0].Goods[1]==1,
   "the leader starts an unrecorded office full, with the island's own goods and the reputation rule");
  Check(Port.ports[0].Market.currentSupply.SequenceEqual(new[]{0f,5f,5f,5f}),"filling an office takes nothing from the stock");
  Time.unscaledTime=4;net.Sent.Clear();sync.Tick();
  Check(!net.Sent.OfType<EconomyStateMsg>().Any(m=>m.Offices!=null),"an office in flight is not sent again");
  sync.OnEconomyState(Shelf(2));Time.unscaledTime=6;sync.Tick();
  Check(net.Sent.OfType<EconomyStateMsg>().Count(m=>m.Offices!=null)==1,"a refused first record is sent again");
  sync.OnEconomyState(Shelf(3,sent.Offices[0]));
  Check(sync.CanAdvanceOffice(office),"a recorded office runs on the leader");
  Time.unscaledTime=8;net.Sent.Clear();sync.Tick();
  Check(net.Sent.Count==0,"an unchanged office is not sent");
  office.GetData()[2]=1;office.GetData()[3]=3;Time.unscaledTime=10;sync.Tick();
  Check(net.Sent.OfType<EconomyStateMsg>().Single().Offices.Single().Goods[3]==3,"an exchange in the office is published");

  CoopBehaviour.Instance=new CoopBehaviour{Dedicated=new CoopBehaviour.DedicatedCargoPilotStub{SupportsAtomicMissionOffice=true,SessionId=1,WorldEpoch=2}};
  sync=OfficeWorld(false,out net,out office);sync.OnEconomyState(Shelf(5,Row(3,1,0,2,1)));
  Check(MissionPatches.Refreshes==1,"a changed office refreshes the open board after its goods have been applied");
  CoopBehaviour.Instance=null;
  Check(office.GetData().SequenceEqual(new[]{1,0,2,1}) && office.Slot==3 && !sync.CanAdvanceOffice(office),"other players show the server's office and do not run it");
  net.Sent.Clear();sync.ReportContractTaken(new Mission{originPort=Port.ports[0],goodPrefab=new ShipItem{Save=new SaveablePrefab{prefabIndex=171}},goodCount=2});
  var take=net.Sent.OfType<EconomyDeltaMsg>().Single();
  Check(take.Seq!=0 && take.Takes.Single().Port==0 && take.Takes[0].Good==1 && take.Takes[0].Count==2,"an accepted contract is taken on the server");
  var reply=Shelf(6,Row(3,0,0,2,0));reply.AckSeq=take.Seq;sync.OnEconomyState(reply);
  office.LoadData(new int[4]);Time.unscaledTime=20;sync.Tick();
  Check(office.GetData().SequenceEqual(new[]{0,0,2,0}),"an office replaced by a load takes the server's goods again");

  SessionGateway.DedicatedEconomyAuthority=true;net.Role=LinkRole.Leader;sync.OnEconomyAuthorityChanged(true);net.Sent.Clear();
  Check(sync.CanAdvanceOffice(office),"a new leader goes on with the same office");
  Time.unscaledTime=22;sync.Tick();
  Check(net.Sent.OfType<EconomyStateMsg>().All(m=>m.Offices==null) && office.GetData().SequenceEqual(new[]{0,0,2,0}),"a new leader does not refill a known office");
  sync.OnEconomyState(Shelf(7,Row(3,0,0,0,0)));
  // The office takes one good from the stock, and a message for only one of the two arrives before the next scan.
  Action exchange=()=>{office.GetData()[0]=1;Port.ports[0].Market.currentSupply[1]-=1f;};
  exchange();sync.OnEconomyState(new EconomyStateMsg{VanillaStock=true,MarketRevision=8,Offices=new[]{Row(3,0,0,2,0)}});
  Check(Port.ports[0].Market.currentSupply[1]==5f && office.GetData().SequenceEqual(new[]{0,0,2,0}),"an office update gives the unsent exchange back to the stock");
  exchange();sync.OnEconomyState(Shelf(9,null));
  Check(Port.ports[0].Market.currentSupply[1]==5f && office.GetData().SequenceEqual(new[]{0,0,2,0}),"a stock update takes the unsent exchange out of the office");
  office.GetData()[3]=2;Port.ports[0].Market.currentSupply[2]-=1f;sync.OnEconomyAuthorityChanged(false);
  Check(office.GetData().SequenceEqual(new[]{0,0,2,0}) && Port.ports[0].Market.currentSupply[2]==5f,"a former leader drops what the server never recorded, in the office and in the stock");
  sync.ReportContractTaken(new Mission{originPort=Port.ports[0],goodPrefab=new ShipItem{Save=new SaveablePrefab{prefabIndex=172}},goodCount=1});
  office.GetData()[2]=0;sync.OnEconomyState(Shelf(10,Row(3,1,0,2,0)));
  Check(office.GetData().SequenceEqual(new[]{1,0,0,0}),"an unconfirmed contract keeps its goods out of the office");
  sync.OnEconomyAuthorityChanged(true);office.LoadData(new int[4]);
  Check(!sync.CanAdvanceOffice(office),"a leader's reloaded office waits for the server's goods");
  sync.Clear();Check(sync.CanAdvanceOffice(office),"after the session the office runs as in the game");
  SessionGateway.IsDedicatedPlaying=false;EconomyOverhaulCompat.MarketsOn=eo;
 }
 public static void Run(){
 SessionGateway.IsDedicatedPlaying=true;SessionGateway.DedicatedEconomyAuthority=true;
 var officeHostNet=new LinkStub{Role=LinkRole.Follower,State=StubState.Connected};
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
 LinkStub net;var sync=Client(out net);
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
 sync.OnEconomyState(new EconomyStateMsg{AckSeq=1});
 Check(Port.ports[0].Market.currentSupply[0]==10,"an ack-only reply drops the acknowledged change from the shown stock");
 var guestView=new Dictionary<string,string>{{"unrelated","keep"},{"SailwindCoop.EO.FeeReputation.Steam.76561234567890123","45,0,0,200"}};
 Check(ClassicEconomyReputation.StripFromGuestSnapshot(guestView) && guestView.Count==1 && guestView["unrelated"]=="keep" &&
      !ClassicEconomyReputation.StripFromGuestSnapshot(guestView),"a guest snapshot drops only the fee reputation older versions kept");
 sync=Client(out net);Trade(sync,0,-1);
 sync.OnEconomyState(new EconomyStateMsg{AckSeq=1,ClassicFeeLevels=new byte[]{1}});
 sync.OnEconomyState(new EconomyStateMsg{AckSeq=1,ClassicCargo=new ClassicCargoEntry[0]});
 Check(Port.ports[0].Market.currentSupply[0]==9,"a reserved Classic payload neither acknowledges nor changes the market");
 var hostNet=new LinkStub{Role=LinkRole.Leader};
 net=new LinkStub{Role=LinkRole.Follower};var finance=new FinancedCargoSync();var item=new ShipItem{Save=new SaveablePrefab{instanceId=7}};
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
 finance.Receive(new FinancedCargoMsg{Enabled=true,InstanceIds=new[]{99}});net.State=StubState.Disconnected;
 Check(!finance.Blocks(item),"disconnect restores local play");net.State=StubState.Connected;finance.Clear();
 Check(!finance.Blocks(item),"new session does not retain old host loan ids");
 hostNet=new LinkStub{Role=LinkRole.Leader};finance=new FinancedCargoSync();
 SessionGateway.IsDedicatedPlaying=SessionGateway.DedicatedEconomyAuthority=true;
 EconomyOverhaulCompat.Loans=new[]{99};finance.Tick(true);
 Check(EconomyOverhaulCompat.Sacrifice(altarContact),"host altar retains its authoritative collection and destruction path");
 Check(hostNet.Sent.Count==1 && ((FinancedCargoMsg)hostNet.Sent[0]).InstanceIds.SequenceEqual(new[]{99}),"the economy leader publishes newly financed cargo immediately");
 finance.Tick(true);Check(hostNet.Sent.Count==1,"unchanged loans do not create duplicate broadcasts");
 EconomyOverhaulCompat.Loans=new int[0];finance.Tick(true);Check(hostNet.Sent.Count==2,"closing the last loan publishes an empty snapshot");
 SessionGateway.IsDedicatedPlaying=SessionGateway.DedicatedEconomyAuthority=false;SessionGateway.Current=null;
 EconomyOverhaulCompat.Loans=new[]{42};
 int detachedScans=EconomyOverhaulCompat.LoanScans;
 finance.Tick(true);
 Check(hostNet.Sent.Count==2 && EconomyOverhaulCompat.LoanScans==detachedScans,"a detached world copy neither scans nor publishes loans");
 EconomyOverhaulCompat.Present=false;EconomyOverhaulCompat.MarketsOn=false;
 // Vanilla live economy: a follower buys water, the economy leader applies the delta; only the server moves FX rates.
 CurrencyMarket.instance=new CurrencyMarket{currentPrices=new[]{1f,0.5f,0.5f,2f}};
 CurrencyExchangeUI.instance=new CurrencyExchangeUI();
 EconomyUI.instance=new EconomyUI();
 Port.ports=new[]{new Port{Market=new IslandMarket{currentSupply=new[]{20f},knownPrices=new[]{new PriceReport()}}}};
 var vClientNet=new LinkStub{Role=LinkRole.Follower,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
 var vClient=new MarketSync();
 var vSeed=new EconomyStateMsg{VanillaStock=true,HasFx=true,Rates=new[]{1.0,0.5,0.5,2.0},Ports=new[]{new MarketPort{Port=0,Supply=new[]{20f}}}};
 vClient.OnEconomyState(vSeed);
 Check(vClient.Mirrors && vClient.MirrorsVanilla && Port.ports[0].Market.PriceUpdates==1 && EconomyUI.instance.Refreshes==1,
       "vanilla follower mirrors markets and refreshes EconomyUI on snapshot");
 vClient.BeginTrade();
 Port.ports[0].Market.currentSupply[0]-=2f;
 CurrencyMarket.instance.currentPrices[0]+=0.1f;
 vClient.EndTrade();
 var vDelta=(EconomyDeltaMsg)vClientNet.Sent.Single();
 Check(vDelta.Changes.Single().Delta==-2f && Math.Abs(vDelta.Rates[0]-0.1)<0.001,
       "vanilla client sends stock and currency trade deltas");
 SessionGateway.IsDedicatedPlaying=true;SessionGateway.DedicatedEconomyAuthority=true;
 var vLeader=new MarketSync();
 Port.ports[0].Market.currentSupply[0]=20f; CurrencyMarket.instance.currentPrices[0]=1f;
 vLeader.OnEconomyDelta(vDelta,new NetPeer());
 Check(Port.ports[0].Market.currentSupply[0]==18f && CurrencyMarket.instance.currentPrices[0]==1f,
       "the economy leader applies a follower's stock delta and leaves currency rates to the server");
 SessionGateway.DedicatedEconomyAuthority=false;
 vLeader.OnEconomyDelta(vDelta,new NetPeer());
 Check(Port.ports[0].Market.currentSupply[0]==18f,"a follower never applies another player's market delta");
 // Vanilla live economy on Dedicated: both economy authority and non-authority send trades as deltas and receive canonical stock.
 SessionGateway.IsDedicatedPlaying=true;SessionGateway.DedicatedEconomyAuthority=true;
 var vDedNet=new LinkStub{Role=LinkRole.Follower,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
 int fxScans=EconomyOverhaulCompat.FxScans;
 var vDed=new MarketSync();
 Port.ports[0].Market.currentSupply[0]=20f;
 vDed.BeginTrade();
 Port.ports[0].Market.currentSupply[0]-=3f;
 vDed.EndTrade();
 Check(vDedNet.Sent.Count==2 && vDedNet.Sent[0] is EconomyStateMsg vs0 && vs0.VanillaStock && vs0.HasFx && vs0.Rates[0]==1.0 &&
       vDedNet.Sent[1] is EconomyDeltaMsg && ((EconomyDeltaMsg)vDedNet.Sent[1]).Changes.Single().Delta==-3f,
       "vanilla dedicated economy authority seeds market and sends its own trade as a delta");
 Check(EconomyOverhaulCompat.FxScans==fxScans,"a world without EO never scans EO rates");
 var vd1=(EconomyDeltaMsg)vDedNet.Sent[1];
 vDed.OnEconomyState(new EconomyStateMsg{VanillaStock=true,MarketRevision=2,Ports=new[]{new MarketPort{Port=0,Supply=new[]{18f}}}});
 Check(Port.ports[0].Market.currentSupply[0]==15f,
       "vanilla dedicated authority preserves its pending water buy over concurrent remote buy");
 vDed.OnEconomyState(new EconomyStateMsg{VanillaStock=true,MarketRevision=3,AckSeq=vd1.Seq,Ports=new[]{new MarketPort{Port=0,Supply=new[]{15f}}}});
 Check(Port.ports[0].Market.currentSupply[0]==15f,
       "vanilla dedicated authority converges cleanly when its buy is acknowledged");
 // Non-authority immediately mirrors on EconomyAuthority=false before first snapshot and refreshes EconomyUI once per multi-port snapshot.
 SessionGateway.DedicatedEconomyAuthority=false;
 var vFollowerNet=new LinkStub{Role=LinkRole.Follower,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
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
 net=new LinkStub{Role=LinkRole.Follower,State=StubState.Connected,HostModFeatures=ModFeatures.None};
 var warehouseSync=new MarketSync();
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
 var vTimeoutNet=new LinkStub{Role=LinkRole.Follower,HostModFeatures=ModFeatures.None,PeerFeatures=ModFeatures.None};
 var vTimeout=new MarketSync();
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
 net=new LinkStub{Role=LinkRole.Follower};sync=new MarketSync();finance=new FinancedCargoSync();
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
 var shopNet=new LinkStub{Role=LinkRole.Follower,State=StubState.Connected};
 var shop=new ShopSync();
 var spawner=new ShopItemSpawner{itemPrefab=new ShipItem{Save=new SaveablePrefab{prefabIndex=3}}};
 spawner.transform.position=shelfPos;
 Time.realtimeSinceStartup=2;
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},null);
 Check(shop.BeforeShelfUpdate(spawner),"a shelf notice outside a WorldServer session is ignored");
 EconomyOverhaulCompat.Present=false;
 BetterTradeBookCompat.Ready=false;
 SessionGateway.IsDedicatedPlaying=true;
 var tradeSync=ItemSync.Instance;
 tradeSync.IsClientSession=true;
 tradeSync.Sold.Clear();
 tradeSync.GameplayNativeRemovals.Clear();
 MarketPatches.StartFixture(true);
 var rejectedGoods=new ShipItem{Save=new SaveablePrefab{instanceId=125,prefabIndex=12}};
 var selectedGoods=new ShipItem{Save=new SaveablePrefab{instanceId=126,prefabIndex=12},ThrowAfterDestroy=true};
 try{ItemPatches.DestroyWarehouseFixture(selectedGoods);}catch(InvalidOperationException){}
 PlayerGold.currency[0]+=3;
 MarketPatches.EndFixture();
 Check(!rejectedGoods.Destroyed && selectedGoods.Destroyed && tradeSync.Sold.SequenceEqual(new[]{126}) &&
    WalletSync.Instance._held.Take(1,out var receipt,out _) && receipt.Sale && receipt.Ids.Single()==126 &&
    tradeSync.GameplayNativeRemovals.SequenceEqual(new[]{selectedGoods}),
    "vanilla sale publishes only the native-selected crate even if a later call throws");
 var skippedGoods=new ShipItem{Save=new SaveablePrefab{instanceId=127,prefabIndex=12},SkipDestroy=true};
 MarketPatches.StartFixture(true);
 ItemPatches.DestroyWarehouseFixture(skippedGoods);
 MarketPatches.EndFixture();
 Check(!skippedGoods.Destroyed && tradeSync.Sold.SequenceEqual(new[]{126}) &&
    !tradeSync.Marked.Contains(skippedGoods) &&
    tradeSync.GameplayNativeRemovals.SequenceEqual(new[]{selectedGoods}),
    "vanilla sale never publishes a skipped native destruction");
 var vetoedGoods=new ShipItem{Save=new SaveablePrefab{instanceId=128,prefabIndex=12}};
 ItemOperationCapture.UncommittedLocalChopSource=vetoedGoods;
 try {
  MarketPatches.StartFixture(true);
  ItemPatches.DestroyWarehouseFixture(vetoedGoods);
  MarketPatches.EndFixture();
 } finally { ItemOperationCapture.UncommittedLocalChopSource=null; }
 Check(!vetoedGoods.Destroyed && vetoedGoods.Save.instanceId==128 &&
    tradeSync.Sold.SequenceEqual(new[]{126}) && !tradeSync.Marked.Contains(vetoedGoods) &&
    tradeSync.GameplayNativeRemovals.SequenceEqual(new[]{selectedGoods}),
    "vanilla sale never records an original-body chop veto as successful native destruction");
 EconomyOverhaulCompat.Present=true;
 var modGoods=new ShipItem{Save=new SaveablePrefab{instanceId=129,prefabIndex=12},sold=true};
 ItemPatches.DestroyWarehouseFixture(modGoods);
 Check(modGoods.Destroyed && tradeSync.Sold.SequenceEqual(new[]{126}) &&
    !tradeSync.Marked.Contains(modGoods),"new warehouse hooks do not replace mod transaction capture");
 EconomyOverhaulCompat.Present=false;
 tradeSync.Authored.Clear();
 var free=new ShipItem{Save=new SaveablePrefab{instanceId=130,prefabIndex=12}};
 MarketPatches.StartFixture(false);
 MarketPatches.TryRecordWarehouseItem(free,130,false);
 MarketPatches.EndFixture();
 MarketPatches.StartFixture(true);
 ItemPatches.DestroyWarehouseFixture(free);
 MarketPatches.EndFixture();
 Check(tradeSync.Authored.SequenceEqual(new[]{false}) && !tradeSync.Marked.Contains(free) &&
    tradeSync.Sold.Last()==130 && !WalletSync.Instance._held.Take(1,out _,out _),
    "zero-price warehouse purchase and sale publish without a payment marker or receipt");
 var paid=new ShipItem{Save=new SaveablePrefab{instanceId=131,prefabIndex=12}};
 MarketPatches.StartFixture(false);
 MarketPatches.TryRecordWarehouseItem(paid,131,false);
 tradeSync.RemappedId=132;
 PlayerGold.currency[0]-=3;
 MarketPatches.EndFixture();
 Check(tradeSync.Authored.SequenceEqual(new[]{false,true}) && WalletSync.Instance._held.Take(1,out receipt,out _) &&
    !receipt.Sale && receipt.Ids.Single()==132,"a late warehouse debit marks the item before publication and uses its remapped ID");
 tradeSync.IsClientSession=false;
 SessionGateway.IsDedicatedPlaying=true;
 SessionGateway.Current=shopNet;
 shopNet.Sent.Clear();
 shop.OnShelfBought(3,shelfPos);
 Check(shopNet.Sent.Single() is ShopTakenMsg && shop.BeforeShelfUpdate(spawner),
    "the buyer reports the purchase and waits for the server's own cooldown notice");
 Time.realtimeSinceStartup=2; CoordSpace.Ready=false;
 var serverShelfReceipt=new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000};
 shop.OnShopTaken(serverShelfReceipt,null);
 Time.realtimeSinceStartup=12; CoordSpace.Ready=true;
 var displayed=new ShipItem{Save=spawner.itemPrefab.Save}; var shopArea=new ShopArea();
 displayed.Display(shopArea,shelfPos); spawner.Stock(displayed);
 Check(!shop.BeforeShelfUpdate(spawner) && displayed.Destroyed && shopArea.itemsForSale.Count==0 && spawner.Empty && spawner.Timer==0,
    "a notice received before the origin was ready still removes the display created later");
 Check(serverShelfReceipt.RemainingMs==30000 && shopNet.Sent.Count==1,"a shelf notice is applied without restamping or relaying it");
 Time.realtimeSinceStartup=32;
 Check(shop.BeforeShelfUpdate(spawner) && spawner.VanillaCanRestock(1),"the game restocks the shelf once the server deadline has passed");
 displayed=new ShipItem{Save=spawner.itemPrefab.Save}; shopArea=new ShopArea();
 displayed.Display(shopArea,shelfPos); spawner.Stock(displayed);
 UnityEngine.Object.Areas=new[]{shopArea};
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},null);
 UnityEngine.Object.Areas=Array.Empty<ShopArea>();
 Check(displayed.Destroyed && spawner.Empty && !shop.BeforeShelfUpdate(spawner),"a loaded display is removed at once and its shelf is held");
 shop.Clear();
 Check(shop.BeforeShelfUpdate(spawner) && spawner.VanillaCanRestock(1),"a shelf notice does not outlive its session");
 Time.realtimeSinceStartup=100;
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},null);
 Time.realtimeSinceStartup=127;
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=5000},null);
 Time.realtimeSinceStartup=130;
 Check(shop.BeforeShelfUpdate(spawner),"delayed ordinary Dedicated replay never extends an active cooldown");
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},null);
 Check(!shop.BeforeShelfUpdate(spawner),"a subsequent Dedicated sale after expiry starts a new cooldown");
 SessionGateway.SupportsShelfReservations=true;
 shop.Clear();
 var stacked=new Vector3{x=shelfPos.x,y=shelfPos.y+0.021f,z=shelfPos.z};
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=stacked,RemainingMs=30000},null);
 Check(shop.BeforeShelfUpdate(spawner),"a reserved shelf never removes the same prefab 2.1 cm below");
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=3,Pos=shelfPos,RemainingMs=30000},null);
 Check(!shop.BeforeShelfUpdate(spawner),"reserved shelf replay still holds the exact native spawner");
 SessionGateway.SupportsShelfReservations=false;
 spawner.itemPrefab.Save.prefabIndex=310;
 Time.realtimeSinceStartup=200;
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=310,Pos=shelfPos,RemainingMs=30000},null);
 Time.realtimeSinceStartup=227;
 shop.OnShopTaken(new ShopTakenMsg{PrefabIndex=310,Pos=shelfPos,RemainingMs=5000},null);
 Time.realtimeSinceStartup=230;
 Check(!shop.BeforeShelfUpdate(spawner),"managed world-content stock retains its own replay policy");
 Time.realtimeSinceStartup=233;
 Check(shop.BeforeShelfUpdate(spawner),"managed stock expires in real time");
 shop.Clear();
 SessionGateway.IsDedicatedPlaying=false;
 SessionGateway.IsDedicatedPlaying=false;SessionGateway.DedicatedEconomyAuthority=false;
 net=new LinkStub{Role=LinkRole.Follower};sync=new MarketSync();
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
 var clockNet=new LinkStub{Role=LinkRole.Follower,HostModFeatures=ModFeatures.SharedMarkets|ModFeatures.EoMarketContinuation124|ModFeatures.EconomyOverhaul};
 var clockSync=new MarketSync();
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
 var seedNet=new LinkStub{Role=LinkRole.Follower,HostModFeatures=clockNet.HostModFeatures};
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
 var boatNet=new LinkStub{Role=LinkRole.Follower};var boats=new BoatSync(boatNet,boatNet.Clock);
 var save=new SaveableObject{extraSetting=true};var root=new Transform{Purchase=new PurchasableBoat{Save=save}};BoatLocator.Boat=root;
 CoopBehaviour.Instance=new CoopBehaviour{Env=new CoopBehaviour.EnvStub{LeaderPhysicsRate=16f}};var pose=new BoatStateMsg{BoatIndex=10,NetId=12,Tick=1,MotionRate=4f};boats.OnBoatState(pose,null);
 Check(boats.Tracked==1 && boats.SourceRate(10)==4f,"owned hull enters the client pose stream with its own stamped rate despite unrelated EnvState");
 save.extraSetting=false;boats.ReleaseBoat(root);boats.OnBoatState(pose,null);pose.Tick=2;boats.OnBoatState(pose,null);
 Check(boats.Tracked==0,"two late production BoatState callbacks cannot recapture released hull");
 save.extraSetting=true;CoopBehaviour.Instance.Env.LeaderPhysicsRate=1f;pose.Tick=3;pose.MotionRate=.5f;boats.OnBoatState(pose,null);
 Check(boats.Tracked==1 && boats.SourceRate(10)==.5f,"repurchased hull accepts production BoatState with a new stamped subunit rate");
 boats.ReleaseBoat(root);root.Purchase=null;pose.MotionRate=0f;boats.OnBoatState(pose,null);
 Check(boats.Tracked==1 && boats.SourceRate(10)==0f,"non-purchasable mod hull accepts paused presentation stamp zero");
 boats.ReleaseBoat(root);boats.Scoped.PendingScopedBoat=10;pose.Tick=4;boats.OnBoatState(pose,null);
 Check(boats.Tracked==0,"scoped staging blocks a late near pose from recreating its remote stream");
 boats.Scoped.PendingScopedBoat=0;pose.Tick=5;boats.OnBoatState(pose,null);
 Check(boats.Tracked==1,"when no scoped staging is pending the legacy receive path remains available");
 CoopBehaviour.Instance=null;MissionOffices();Console.WriteLine("Compatibility logic: "+passed+" passed (stub game/transport; Unity acceptance remains open)");
 }
}
'@
$sources = @('Net/Messages/MissionOffices.cs', 'Sync/Economy/MarketSync.MissionOffices.cs', 'Sync/Economy/MarketSync.MissionPrices.cs', 'Net/Messages/DedicatedFxGrant.cs', 'Net/Messages/DedicatedDemand.cs', 'Sync/Economy/MarketQuoteBuilder.cs', 'Sync/Economy/ClassicEconomyReputation.cs', 'Sync/Economy/MarketSync.cs', 'Sync/Economy/FinancedCargoSync.cs', 'Sync/Economy/OfficeStateSync.cs', 'Sync/Economy/ShelfPurchaseReplay.cs','Net/Messages/NativeShelfGeometry.cs') | ForEach-Object {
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
$sources += [regex]::Replace((Get-Content (Join-Path $repo 'Sync/Economy/HeldTrades.cs') -Raw), '(?m)^using [^\r\n]+;\r?\n', '')
$wallet = Get-Content (Join-Path $repo 'Sync/Economy/WalletSync.cs') -Raw
$sources += 'namespace SailwindCoop.Sync { internal sealed partial class WalletSync {' +
    (Get-ProductionMethod $wallet 'internal static void PublishCargoPurchases(') +
    (Get-ProductionMethod $wallet 'internal static void PublishCargoSales(') +
    (Get-ProductionMethod $wallet 'internal void RecordTrade(') +
    (Get-ProductionMethod $wallet 'internal static int[] CargoTradeDifference(') + '}}'
$market = Get-Content (Join-Path $repo 'Sync/Economy/MarketPatches.cs') -Raw
$sources += 'namespace SailwindCoop.Sync { internal static partial class MarketPatches {' +
    (Get-ProductionMethod $market 'private sealed class VanillaTrade') +
    (Get-ProductionMethod $market 'internal static bool TryRecordWarehouseItem(') +
    (Get-ProductionMethod $market 'private static Exception EndVanillaTrade(') + '}}'
$sources += 'namespace SailwindCoop.Sync {' + (Get-ProductionMethod $shop 'public sealed class ShopSync') + '}'
$coop = Get-Content (Join-Path $repo 'Runtime/CoopBehaviour.cs') -Raw
$shelfScope = [regex]::Match($coop, 'internal bool HasDedicatedSceneOrTransition\s*=>[^;]+;')
if (!$shelfScope.Success) { throw 'Missing production shelf scope classifier' }
$sources += 'namespace SailwindCoop.Runtime { internal sealed partial class CoopBehaviour {' + $shelfScope.Value + '}}'
$guards = foreach ($signature in @('private static bool RefuseFinancedUnseal(', 'private static bool RefuseFinancedSacrifice(', 'private static void RefuseFinancedSale(', 'private static bool RefuseFinancedUse(', 'private static bool TradeBegin(', 'internal static void OnGuestWorldLoaded(', 'internal static void ClearSettledLoans(')) {
    Get-ProductionMethod $compat $signature
}
$financeSource = Get-Content (Join-Path $repo 'Sync/Compat/EconomyOverhaulCompat.Finance.cs') -Raw
foreach ($signature in @('private static bool AllowLoanDebit(', 'private static bool BeforeLoanClose(', 'private static void AfterLoanClose(')) {
    $guards += Get-ProductionMethod $financeSource $signature
}
$pilotCompat = Get-Content (Join-Path $repo 'Sync/Compat/EconomyOverhaulCompat.CargoPilot.cs') -Raw
$guards += Get-ProductionMethod $pilotCompat 'internal static bool AllowLiveMarketTrade('
$tradePatches = Get-Content (Join-Path $repo 'Sync/Economy/AuthoritativeCargoTradePatches.cs') -Raw
$sources += 'namespace SailwindCoop.Sync { internal static partial class AuthoritativeCargoTradePatches {' +
    (Get-ProductionMethod $tradePatches 'private static bool AllowFallbackTrade(') + '}}'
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
$warehouse = foreach ($signature in @('private struct DestroyBefore', 'private sealed class WarehouseSale', 'private static void DestroyWarehouseSale(',
        'private static void PostWarehouseDestroy(')) {
    Get-ProductionMethod $items $signature
}
$itemSource = 'namespace SailwindCoop.Sync { public static partial class ItemPatches {' +
    (Get-ProductionMethod $items 'private static bool PreUnseal(') + ($warehouseDeclarations -join "`n") +
    ($warehouse -join "`n") + @'
    private static bool _nativeItemRangeEvictionBound;
    [ThreadStatic] private static ShipItem _nativeRangeEvictionItem;
    public static void DestroyWarehouseFixture(ShipItem item)=>DestroyWarehouseSale(item);
    public static void CompleteWarehouseFixture(ShipItem item,bool ran)=>PostWarehouseDestroy(item,ran,default(DestroyBefore));
    }}
'@
Add-Type -TypeDefinition ($stub + ($sources -join "`n") + $guardSource + $boatSource + $itemSource) -IgnoreWarnings -WarningAction SilentlyContinue
[CompatChecks]::Run()
