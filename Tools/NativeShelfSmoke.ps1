# Drive the production client reservation and shop prefix/finalizer with a stand-in
# for Unity's pointer, panel and the 1.0.2 debit site. No game/profile is loaded.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$client = Get-Content (Join-Path $root 'Runtime/Session/DedicatedClientSession.NativeShelf.cs') -Raw
$shop = Get-Content (Join-Path $root 'Sync/Economy/ShopSync.cs') -Raw
$start = $shop.IndexOf('private sealed class BuyState')
$end = $shop.IndexOf('private sealed class Sale', $start)
$hooks = $shop.Substring($start, $end - $start)
$stub = @'
namespace UnityEngine {
 public struct Vector3 {}
 public static class Time { public static float realtimeSinceStartup; }
 public class GameObject { public bool activeInHierarchy=true; }
}
namespace HarmonyLib {
 public static class AccessTools {
  public static System.Reflection.FieldInfo Field(Type t,string name)=>t.GetField(name);
 }
}
namespace SailwindCoop.Net {
 public enum ShopKind { ReserveShelf, ConfirmShelf, ReleaseShelf }
 public enum ShopFailReason { None, ItemNotFound }
 public class ShopRequestMsg {
  public ShopKind Kind; public int InstanceId,PrefabIndex; public ushort KeeperIndex;
  public Vector3 RealPos; public uint ShelfBubble,ShelfEpoch,ShelfLeader;
 }
 public class ShopResultMsg { public int InstanceId; public ShopKind Kind; public bool Ok; public ShopFailReason Reason; }
}
namespace SailwindCoop.WorldServer {
 public static class VanillaShelfSites {
  public static bool Resolve(int prefab,Vector3 shelf,out ushort slot,out Vector3 pos){
   slot=1;pos=shelf;return prefab==67;
  }
 }
}
public class NotificationUi { public static NotificationUi instance; public void ShowNotification(string text){} }
public class PickupableItem { public GoPointer held,pointedAtBy; }
public class Good {}
public static class PlayerGold { public static int[] currency={20}; }
public class GoPointer {
 public ShipItem ray,hand;
 public ShipItem GetPointedAtItem()=>ray;
 public PickupableItem GetHeldItem()=>hand;
}
public class ShipItem:PickupableItem {
 public GameObject gameObject=new GameObject(); public bool sold;
 public SaveablePrefab prefab=new SaveablePrefab();
 public T GetComponent<T>() where T:class=>prefab as T;
 public void OnAltActivate(Shopkeeper keeper)=>keeper.TryToSellItem(this);
}
public class SaveablePrefab { public int prefabIndex=67; }
public class BuyItemUI {
 public static BuyItemUI instance=new BuyItemUI(); public ShipItem activeItem;
 public Shopkeeper activeShopkeeper; public bool playerIsSelling; public GameObject menu=new GameObject();
 public void ClickBuyOrSell()=>activeShopkeeper.TryToSellItem(activeItem);
}
public class ShopArea { public System.Collections.Generic.List<ShipItem> itemsForSale=new System.Collections.Generic.List<ShipItem>(); }
public class Shopkeeper {
 public GameObject gameObject=new GameObject(); public ShopArea shop=new ShopArea(); public int price=7;
 public int wallet { get => PlayerGold.currency[0]; set => PlayerGold.currency[0]=value; }
 public bool partialSale;
 public int GetLocalPrice(ShipItem item)=>price;
 public void TryToSellItem(ShipItem item)=>ShopPatches.Invoke(this,item);
}
public static class GameState { public static bool playing=true,currentlyLoading; }
namespace SailwindCoop.Sync {
 public static class SessionGateway { public static bool SupportsShelfReservations=true; }
 public class WalletSync {
  public static WalletSync Instance; public void FlushDedicatedDelta(){}
  public static int[] CargoTradeDifference(int[] before)=>new[]{PlayerGold.currency[0]-before[0]};
  public void RecordTrade(int[] before,bool sale,ShipItem[] items){}
 }
 public static class InteractionContext { public static bool Suppressed; }
 public static class CoordSpace { public static bool Ready=true; }
 public class ShopSync {
  public static ShopSync Instance=new ShopSync(); public int grants,legacy;
  public static bool ShelfPlace(ShipItem item,out Vector3 p){p=default;return true;}
  public void OnBought(ShipItem item)=>grants++;
  public void OnShelfBought(int id, Vector3 pos)=>legacy++;
 }
 public class ItemSync {
  public static ItemSync Instance=new ItemSync(); public bool CanAuthorSharedPrefab(int prefab)=>true;
  public void MarkWalletTrade(ShipItem item,bool sale){}
 }
 public static class ShopPatches {
  public static void Invoke(Shopkeeper keeper, ShipItem item) {
   bool run=PreBuy(keeper,item,out var state);
   try {
    if (!run||keeper.wallet<keeper.price) return;
    keeper.shop.itemsForSale.Remove(item);
    item.sold=true;
    if (keeper.partialSale) return;
    keeper.wallet-=keeper.price;
    MarkPurchasePaid(item);
   } finally {FinishBuy(state,null);}
  }
  HOOKS
 }
}
namespace SailwindCoop {
 public static class Plugin { public static Log Logger=new Log(); public class Log { public void LogWarning(string message){throw new Exception(message);} } }
}
namespace SailwindCoop.Runtime {
 public class CoopBehaviour { public static CoopBehaviour Instance=new CoopBehaviour(); public DedicatedClientSession Dedicated; }
 public enum DedicatedClientState { Playing }
 public sealed partial class DedicatedClientSession {
  // This fixture drives the negotiated ReserveShelf route. Atomic checkout has its own contract.
  public bool SupportsNativeShelfCheckout => false;
  private sealed class NativeShelfClick { public ShipItem PanelItem; public bool Panel; public float ExpiresAt; }
  private NativeShelfClick _nativeShelfQuote;
  private void ResetNativeShelfCheckout() { _nativeShelfQuote=null; }
  public void RequestNativeShelfCheckout(Shopkeeper keeper, ShipItem item) => throw new InvalidOperationException("unexpected atomic checkout");
  public bool IsConnected=true;
  public DedicatedClientState State;
  private DedicatedClientSession _authority=>this;
  public bool HasBubbleAssignment=true; public uint ActiveBubbleId=10,ActiveBubbleEpoch=3,LeaderNetId=2;
  private int sent; private ShopKind last;
  private void Send(ShopRequestMsg msg) {sent++;last=msg.Kind;}
  private void Reply(int seq,bool ok=true)=>ReceiveShelfGrant(new ShopResultMsg {InstanceId=seq,Kind=ShopKind.ReserveShelf,Ok=ok});
  public static void Check(bool ok){if(!ok) throw new Exception("Stale or repeated native shelf purchase.");}
  public static void Run(){
   var session=CoopBehaviour.Instance.Dedicated=new DedicatedClientSession {SupportsShelfReservations=true};
   var keeper=new Shopkeeper();
   var item=new ShipItem();
   var pointer=item.pointedAtBy=new GoPointer {ray=item};
   keeper.shop.itemsForSale.Add(item);
   item.OnAltActivate(keeper);item.OnAltActivate(keeper);
   Check(session.sent==1 && keeper.wallet==20 && !item.sold);
   pointer.hand=new ShipItem();session.Reply(1);
   Check(!item.sold && session.last==ShopKind.ReleaseShelf);
   pointer.hand=null;item.OnAltActivate(keeper);pointer.ray=null;session.Reply(2);
   Check(!item.sold && session.last==ShopKind.ReleaseShelf);
   pointer.ray=item;item.OnAltActivate(keeper);session.ActiveBubbleEpoch++;session.Reply(3);
   Check(!item.sold && session.last==ShopKind.ReleaseShelf);
   item.OnAltActivate(keeper);session._pendingShelf.Start-=4*Stopwatch.Frequency;session.Reply(4);
   Check(!item.sold && session.last==ShopKind.ReleaseShelf);
   item.OnAltActivate(keeper);session.Reply(5,false);Check(!item.sold);
   item.OnAltActivate(keeper);keeper.price++;session.Reply(6);
   Check(!item.sold && session.last==ShopKind.ReleaseShelf);
   var panel=BuyItemUI.instance;panel.activeItem=item;panel.activeShopkeeper=keeper;item.pointedAtBy=null;
   session._nativeShelfQuote=new NativeShelfClick {PanelItem=item,ExpiresAt=4};
   Check(session.AwaitingShelfSelection(item) && !session.AwaitingShelfSelection(new ShipItem()));
   Time.realtimeSinceStartup=4;
   Check(!session.AwaitingShelfSelection(item));
   Time.realtimeSinceStartup=0;
   session.CancelShelfPanel();
   Check(session._nativeShelfQuote!=null); // R with an unrelated panel open
   session._nativeShelfQuote.Panel=true;
   session.CancelShelfPanel();
   panel.activeItem=null;panel.activeItem=item; // same panel reopened before the old quote arrives
   Check(session._nativeShelfQuote==null && !session.AwaitingShelfSelection(item));
   session._nativeShelfQuote=new NativeShelfClick {PanelItem=item,Panel=true,ExpiresAt=4};
   session.ResetNativeShelfCheckout();
   Check(!session.AwaitingShelfSelection(item));
   panel.ClickBuyOrSell();
   Check(session.AwaitingShelfSelection(item) && !session.AwaitingShelfSelection(new ShipItem()));
   long clicked=session._pendingShelf.Start;session._pendingShelf.Start-=4*Stopwatch.Frequency;
   Check(!session.AwaitingShelfSelection(item));
   session._pendingShelf.Start=clicked;
   session.CancelShelfPanel();session.Reply(7);
   Check(!session.AwaitingShelfSelection(item));
   Check(!item.sold && session.last==ShopKind.ReleaseShelf);
   panel.ClickBuyOrSell();session.Reply(8);session.Reply(8);
   Check(!session.AwaitingShelfSelection(item));
   Check(item.sold && keeper.wallet==12 && ShopSync.Instance.grants==1 && ShopSync.Instance.legacy==0 &&
      session.last==ShopKind.ConfirmShelf);
   item=panel.activeItem=new ShipItem();keeper.shop.itemsForSale.Add(item);
   keeper.price=13;panel.ClickBuyOrSell();session.Reply(9);
   Check(!item.sold && session.last==ShopKind.ReleaseShelf && keeper.wallet==12);
   keeper.price=1;keeper.partialSale=true;panel.ClickBuyOrSell();session.Reply(10);
   Check(session.last==ShopKind.ReserveShelf && keeper.wallet==12 && ShopSync.Instance.grants==1);
   keeper.partialSale=false;
   panel.activeItem=null;
   item=new ShipItem {held=pointer};pointer.hand=item;
   keeper.shop.itemsForSale.Add(item);
   item.OnAltActivate(keeper);session.Reply(11);
   Check(session.last==ShopKind.ConfirmShelf && keeper.wallet==11 && ShopSync.Instance.grants==2);
   item=new ShipItem {pointedAtBy=pointer};pointer.hand=null;pointer.ray=item;
   keeper.shop.itemsForSale.Add(item);
   item.OnAltActivate(keeper);session.Reply(12);
   Check(session.last==ShopKind.ConfirmShelf && keeper.wallet==10 && ShopSync.Instance.grants==3);
   item=new ShipItem {pointedAtBy=pointer};pointer.ray=item;keeper.shop.itemsForSale.Add(item);
   item.OnAltActivate(keeper);session.ResetShelfReservations();session.Reply(13);
   Check(!item.sold && keeper.wallet==10);
   SessionGateway.SupportsShelfReservations=false;
   item.OnAltActivate(keeper);Check(keeper.wallet==9 && ShopSync.Instance.legacy==1);
  }
 }
}
'@
Add-Type -TypeDefinition ($client + $stub.Replace('HOOKS',$hooks)) -IgnoreWarnings -WarningAction SilentlyContinue
[SailwindCoop.Runtime.DedicatedClientSession]::Run()
Write-Output 'PASS native R and panel shelf client guard (stand-in game, no Unity)'
