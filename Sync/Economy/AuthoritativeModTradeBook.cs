using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Both supported books expose the same selection contract. Read the actual
    // hovered Buy/Sell button, not global modifier keys or a locally priced Quote.
    // The presence of a hired cart is not proof that the player selected it.
    internal sealed class AuthoritativeModTradeBook
    {
        private readonly Type _ui;
        private readonly MethodInfo _quantity, _cart;
        private readonly FieldInfo _buy, _sell;

        private AuthoritativeModTradeBook(Type ui, MethodInfo quantity, MethodInfo cart, FieldInfo buy, FieldInfo sell)
        { _ui = ui; _quantity = quantity; _cart = cart; _buy = buy; _sell = sell; }

        internal static AuthoritativeModTradeBook Bind(Type bulk, Type ui)
        {
            if (bulk == null || ui == null || !typeof(UnityEngine.Component).IsAssignableFrom(ui)) return null;
            var count = AccessTools.DeclaredMethod(bulk, "Quantity", new[] { typeof(GoPointerButton) });
            var cart = AccessTools.DeclaredMethod(ui, "get_CartSelected", Type.EmptyTypes);
            var buy = AccessTools.DeclaredField(typeof(EconomyUI), "buyButton");
            var sell = AccessTools.DeclaredField(typeof(EconomyUI), "sellButton");
            if (count?.IsStatic != true || count.ReturnType != typeof(int) || cart?.IsStatic != false ||
                cart.ReturnType != typeof(bool) || buy?.FieldType != typeof(EconomyUIButton) ||
                sell?.FieldType != typeof(EconomyUIButton)) return null;
            return new AuthoritativeModTradeBook(ui, count, cart, buy, sell);
        }

        internal bool? IsCartSelected(EconomyUI ui)
        {
            var book = ui.GetComponent(_ui);
            return book == null ? (bool?)null : (bool)_cart.Invoke(book, null);
        }

        internal int Quantity(EconomyUI ui, bool buy)
        {
            var button = (buy ? _buy : _sell).GetValue(ui) as EconomyUIButton;
            return button == null ? 0 : (int)_quantity.Invoke(null, new object[] { button });
        }

        internal static bool CanQuoteWarehouse(bool buy, bool? cartSelected, int quantity) =>
            cartSelected == false && quantity >= 1 && quantity <= CargoTxWire.NativeLimit && (!buy || quantity == 1);
    }
}
