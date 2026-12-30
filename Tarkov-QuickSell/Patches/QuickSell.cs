using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using EFT.Trading;
using EFT.UI;
using EFT.UI.Ragfair;
using EFT.Utilities;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SPTushonka.Reflection.Patching;
using SPTushonka.Reflection.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TMPro;
using UIFixesInterop;
using UnityEngine;

namespace QuickSell.Patches
{
    /// <summary>
    /// SimpleContextMenu has two entry points that build a context menu for an item:
    /// Show&lt;T&gt;(position, contextInteractions, names, item) and
    /// ShowMenu&lt;T&gt;(position, contextInteractions, names, icons, item).
    /// In 4.0 this was a single obfuscated method_0.
    ///
    /// Both are patched. If Show delegates to ShowMenu the prefix runs twice, which is harmless -
    /// adding the entries is idempotent (same keys, same values). Patching only one risks missing
    /// whichever path the game actually takes, with no error to explain the absence.
    /// </summary>
    internal class ContextMenuShowPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => ContextMenuPatch.FindMenuMethod("Show");

        [PatchPrefix]
        private static void Prefix(ContextInteractions<EItemInfoButton> contextInteractions, Item item)
            => ContextMenuPatch.AddQuickSellEntries(contextInteractions, item);
    }

    internal class ContextMenuShowMenuPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => ContextMenuPatch.FindMenuMethod("ShowMenu");

        [PatchPrefix]
        private static void Prefix(ContextInteractions<EItemInfoButton> contextInteractions, Item item)
            => ContextMenuPatch.AddQuickSellEntries(contextInteractions, item);
    }

    /// <summary>Selling logic, shared by the context menu entries and the keybinds.</summary>
    internal static class ContextMenuPatch
    {
        // The "unload ammo" sprite is reused for both menu entries. Fetching it per right-click was
        // wasteful; it never changes, so it is fetched once.
        private static Sprite _menuSprite;
        private static bool _menuSpriteFetched;
        private static readonly List<object> RetainedCallbacks = new();

        private static void RetainCallback(object callback)
        {
            if (callback == null) return;
            RetainedCallbacks.Add(callback);
            if (RetainedCallbacks.Count > 128)
                RetainedCallbacks.RemoveAt(0);
        }

        private static Sprite MenuSprite
        {
            get
            {
                if (_menuSpriteFetched) return _menuSprite;
                _menuSpriteFetched = true;
                _menuSprite = ResourcesCache.Pop<Sprite>("Characteristics/Icons/UnloadAmmo");
                return _menuSprite;
            }
        }

        internal static MethodBase FindMenuMethod(string name)
        {
            // Requiring an Item parameter disambiguates the two Show overloads: only one takes an
            // Item, the other takes an icons dictionary.
            var method = typeof(SimpleContextMenu)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                    m.Name == name
                    && m.IsGenericMethodDefinition
                    && m.GetParameters().Any(p => typeof(Item).IsAssignableFrom(p.ParameterType)));

            if (method == null)
            {
                Plugin.LogSource?.LogError(
                    $"QuickSell: SimpleContextMenu.{name}<T>(... Item ...) not found. " +
                    "That context menu path will not get QuickSell entries.");
                return null;
            }

            return method.MakeGenericMethod(typeof(EItemInfoButton));
        }

        internal static IEftSession GetSession()
        {
            // Prefer the live inventory context, then fall back to SPT 5's backend-session
            // accessor. The old MainMenuShowOperation reflection path was removed in SPT 5.
            var fromUi = ItemUiContext.Instance?.Session;
            if (fromUi != null) return fromUi;

            return Singleton<ClientApplication<IEftSession>>.Instance?.GetClientBackEndSession();
        }

        internal static void AddQuickSellEntries(
            ContextInteractions<EItemInfoButton> contextInteractions,
            Item item)
        {
            if (contextInteractions is not InventoryItemContextInteractions) return;
            if (item == null) return;
            if (ModEnvironment.IsInRaid) return;

            // The patched menu is already restricted to InventoryItemContextInteractions,
            // so there is no need to depend on the removed private ItemContext field.
            if (Singleton<MenuUI>.Instantiated &&
                Singleton<MenuUI>.Instance.HideoutAreaTransferItemsScreen != null &&
                Singleton<MenuUI>.Instance.HideoutAreaTransferItemsScreen.isActiveAndEnabled) return;

            // Where an item may be sold from - stash, and optionally containers you are carrying.
            // See SellLocation.
            if (!SellLocation.IsSellable(item)) return;

            // Was .Dictionary_0 in 4.0. The public DynamicInteractions property is a read-only
            // IEnumerable, so the backing dictionary is needed in order to add entries.
            var dynamicInteractions = contextInteractions._dynamicInteractions;
            if (dynamicInteractions == null) return;

            if (Plugin.EnableQuickSellFlea)
            {
                Action fleaActionManaged = () => SellToFlea(item);
                Il2CppSystem.Action fleaAction = fleaActionManaged;
                dynamicInteractions["QuickSell (Flea)"] = new DynamicContextInteraction(
                    "QuickSell (Flea)", "QuickSell (Flea)", fleaAction, MenuSprite, null, null);
            }

            if (Plugin.EnableQuickSellTraders)
            {
                Action traderActionManaged = () => SellToTraders(item);
                Il2CppSystem.Action traderAction = traderActionManaged;
                dynamicInteractions["QuickSell (Trader)"] = new DynamicContextInteraction(
                    "QuickSell (Trader)", "QuickSell (Trader)", traderAction, MenuSprite, null, null);
            }
        }

        // ------------------------------------------------------------------ traders

        public static void SellToTraders(Item item)
        {
            try
            {
                var session = GetSession();
                if (session == null)
                {
                    Utils.SendError("Session is not available");
                    return;
                }

                // Assortments are loaded ONCE for the whole operation. SPT 5 refreshes them
                // asynchronously; defer this sale until the trader price data is actually ready
                // instead of treating a temporary null price as "nobody buys this item".
                TraderService.EnsureAllAssortments(session);
                if (TraderService.QueueUntilAssortmentsReady(session, item, () =>
                    {
                        if (item != null && SellLocation.IsSellable(item))
                            SellToTraders(item);
                    }))
                    return;

                var items = GetItemsToSell(item);

                // Each item is priced ONCE and the winning trader kept. Previously SelectTrader ran
                // here to build the total and then again inside the sell, doubling a full trader
                // sweep per item.
                var offers = new List<(Item Item, Trader Trader, int Price)>(items.Count);
                var total = 0;

                foreach (var candidate in items)
                {
                    if (TraderService.TryGetBestOffer(candidate, session, out var trader, out var price))
                    {
                        offers.Add((candidate, trader, price));
                        total += price;
                    }
                }

                if (offers.Count == 0)
                {
                    Utils.SendError("No items can be sold to traders");
                    return;
                }

                var byId = offers.ToDictionary(o => o.Item.Id);

                ConfirmWindow(
                    () =>
                    {
                        var soundGate = new SellSoundGate(Plugin.TraderSellSound);

                        if (IsMultiSelectActive())
                        {
                            MultiSelect.Apply(selected =>
                            {
                                if (selected != null && byId.TryGetValue(selected.Id, out var offer))
                                    ExecuteTraderSale(session, offer.Item, offer.Trader, offer.Price, soundGate.OnResult);
                            }, ItemUiContext.Instance);
                            return;
                        }

                        foreach (var offer in offers)
                            ExecuteTraderSale(session, offer.Item, offer.Trader, offer.Price, soundGate.OnResult);
                    },
                    "to the traders",
                    offers.Count,
                    total);
            }
            catch (Exception ex)
            {
                Utils.SendError(ex.ToString());
                Plugin.LogSource.LogWarning(ex.ToString());
            }
        }

        /// <summary>Sells one item to an already-chosen trader at an already-known price.</summary>
        private static void ExecuteTraderSale(IEftSession session, Item item, Trader trader, int price, Action<IResult> onResult)
        {
            try
            {
                if (session == null || item == null || trader == null)
                {
                    Utils.SendError("Trader sale session or item is no longer available");
                    return;
                }

                // SPT 5 moved the sell operation onto IEftSession. The old private
                // Trader._trading / ITradingSession field path is not the supported API.
                var references = new Il2CppReferenceArray<TradingItemReference>(1);
                references[0] = new TradingItemReference
                {
                    Item = item,
                    Count = item.StackObjectsCount,
                    SchemeId = 0
                };

                Action<IResult> callbackManaged = result =>
                {
                    try
                    {
                        if (result != null && result.Succeed)
                            trader.Info?.SetSoldToTraderItem(item.StringTemplateId, item.StackObjectsCount);
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogSource?.LogWarning($"QuickSell: could not update trader sold-item history: {ex.Message}");
                    }

                    try { onResult?.Invoke(result); }
                    catch (Exception ex)
                    {
                        Plugin.LogSource?.LogWarning($"QuickSell: trader sale callback failed: {ex.Message}");
                    }
                };

                Callback nativeCallback = callbackManaged;
                RetainCallback(callbackManaged);
                RetainCallback(nativeCallback);
                session.ConfirmSell(trader.Id, references, price, nativeCallback);
            }
            catch (Exception ex)
            {
                Utils.SendError(ex.ToString());
                Plugin.LogSource.LogWarning(ex.ToString());
            }
        }

        // ------------------------------------------------------------------ flea

        public static void SellToFlea(Item item)
        {
            try
            {
                if (!Singleton<MenuUI>.Instantiated || Singleton<MenuUI>.Instance?.TradingScreen == null)
                {
                    Utils.SendError("MenuUI is not available");
                    return;
                }

                var session = GetSession();
                if (session == null) return;

                // The old MainMenuShowOperation lookup was removed in SPT 5. The item already
                // exposes its owning inventory controller, and the stash grid comes from the live
                // profile inventory.
                var inventoryController = item?.Owner?.TryCast<ItemController>();
                var stash = session.Profile?.Inventory?.Stash;
                if (inventoryController == null || stash?.Grids == null || stash.Grids.Count == 0)
                {
                    Utils.SendError("Could not load inventory");
                    return;
                }

                var ragFair = session.RagFair;
                if (!ragFair.Available)
                {
                    Utils.SendError("Flea market is not available");
                    return;
                }

                var helper = new RagfairNewOfferContext(
                    stash.Grids[0], inventoryController, ragFair);
                var items = GetItemsToSell(item);
                var validItems = items.Where(i => helper.HighlightedAtRagfair(i)).ToList();

                if (validItems.Count == 0)
                {
                    Utils.SendError("No items can be sold on the flea");
                    return;
                }

                if (!Plugin.IgnoreFleaCapacity &&
                    ragFair.MyOffersCount + validItems.Count > ragFair.GetMaxOffersCount(ragFair.MyRating))
                {
                    Utils.SendError("Not enough flea offer slots");
                    return;
                }

                // Flea price is per template; one lookup covers every copy of the same template.
                var templates = new HashSet<string>(validItems.Select(i => i.TemplateId.ToString()));

                // Cache hits fire the RequestIfMissing callback synchronously, so including cached
                // templates could double-fire the confirmation when everything is already cached.
                var uncached = templates.Where(t => !FleaPriceCache.TryGet(t, out _)).ToList();

                if (uncached.Count == 0)
                {
                    ShowFleaConfirmation(validItems, session);
                    return;
                }

                var outstanding = uncached.Count;
                var gate = new object();

                foreach (var templateId in uncached)
                {
                    FleaPriceCache.RequestIfMissing(ragFair, templateId, _ =>
                    {
                        bool ready;
                        lock (gate) { ready = --outstanding == 0; }
                        if (ready) ShowFleaConfirmation(validItems, session);
                    });
                }
            }
            catch (Exception ex)
            {
                Utils.SendError(ex.ToString());
                Plugin.LogSource.LogWarning(ex.ToString());
            }
        }

        private static void ShowFleaConfirmation(List<Item> validItems, IEftSession session)
        {
            try
            {
                var prices = new Dictionary<string, int>();
                var total = 0;
                var totalFee = 0;

                foreach (var candidate in validItems)
                {
                    if (!FleaPriceCache.TryGet(candidate.TemplateId, out var avg)) continue;

                    // Use the same quality-aware formula as the tooltip. Partially used meds,
                    // food/drinks and other resource items are scaled by what remains; stackable
                    // items such as ammo still use a per-unit listing price here.
                    var price = FleaListingPrice.GetListingUnitPrice(candidate, avg);
                    if (price <= 0) continue;

                    prices[candidate.Id] = price;
                    total += price * candidate.StackObjectsCount;

                    // Tax stays PER ITEM even though price is per template: the fee depends on the
                    // individual item's stack size and condition, not just its type.
                    totalFee += (int)Math.Ceiling(
                        PriceCalculator.CalculateTaxPrice(candidate, candidate.StackObjectsCount, price, false));
                }

                if (prices.Count == 0)
                {
                    Utils.SendError("Could not determine flea prices");
                    return;
                }

                ConfirmWindow(
                    () =>
                    {
                        var soundGate = new SellSoundGate(Plugin.FleaListingSound);

                        if (IsMultiSelectActive())
                        {
                            MultiSelect.Apply(selected =>
                            {
                                if (selected != null && prices.TryGetValue(selected.Id, out var price))
                                    DoFleaOffer(selected, session, price, soundGate.OnResult);
                            }, ItemUiContext.Instance);
                            return;
                        }

                        foreach (var candidate in validItems)
                        {
                            if (prices.TryGetValue(candidate.Id, out var price))
                                DoFleaOffer(candidate, session, price, soundGate.OnResult);
                        }
                    },
                    "on the flea",
                    prices.Count,
                    total,
                    totalFee);
            }
            catch (Exception ex)
            {
                Utils.SendError(ex.ToString());
                Plugin.LogSource.LogWarning(ex.ToString());
            }
        }

        private static void DoFleaOffer(Item item, IEftSession session, int price, Action<bool> onResult)
        {
            ItemAddress parent = null;
            ItemController itemController = null;
            bool finished = false;

            try
            {
                if (item == null || session?.RagFair == null)
                {
                    onResult?.Invoke(false);
                    return;
                }

                var ragFair = session.RagFair;
                parent = item.Parent;
                itemController = item.Owner?.TryCast<ItemController>();

                if (parent == null || itemController == null || !ragFair.Available)
                {
                    onResult?.Invoke(false);
                    return;
                }

                var requirement = new BarterTemplate
                {
                    _tpl = (string)CurrencyUtil.GetCurrencyId(ECurrencyType.RUB),
                    count = price,
                    onlyFunctional = true
                };

                parent.RaiseRemoveEvent(item, CommandStatus.Begin, itemController);

                Action nativeDoneManaged = () =>
                {
                    if (finished) return;
                    finished = true;

                    bool sameAddress = false;
                    try
                    {
                        var currentAddress = item != null ? item.CurrentAddress : null;
                        sameAddress = currentAddress != null && parent != null &&
                            parent.Equals(currentAddress);
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogSource?.LogWarning($"QuickSell: could not verify flea transfer: {ex.Message}");
                    }

                    bool succeeded = !sameAddress;
                    try
                    {
                        parent.RaiseRemoveEvent(
                            item,
                            succeeded ? CommandStatus.Succeed : CommandStatus.Failed,
                            itemController);
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogSource?.LogWarning($"QuickSell: flea transfer completion failed: {ex.Message}");
                    }

                    try { onResult?.Invoke(succeeded); }
                    catch (Exception ex)
                    {
                        Plugin.LogSource?.LogWarning($"QuickSell: flea completion callback failed: {ex.Message}");
                    }
                };

                Il2CppSystem.Action nativeDone = nativeDoneManaged;
                RetainCallback(nativeDoneManaged);
                RetainCallback(nativeDone);
                var itemIds = new Il2CppStringArray(new[] { item.Id });
                var requirements = new Il2CppReferenceArray<BarterTemplate>(new[] { requirement });
                ragFair.AddOffer(false, itemIds, requirements, nativeDone);
            }
            catch (Exception ex)
            {
                if (!finished)
                {
                    finished = true;
                    try
                    {
                        if (parent != null && item != null && itemController != null)
                            parent.RaiseRemoveEvent(item, CommandStatus.Failed, itemController);
                    }
                    catch { }

                    try { onResult?.Invoke(false); } catch { }
                }

                Utils.SendError(ex.ToString());
                Plugin.LogSource?.LogWarning(ex.ToString());
            }
        }

        // ------------------------------------------------------------------ shared

        /// <summary>
        /// Handles the optional QuickSell completion sound without changing the sale callback flow.
        /// Trader and flea sounds can be enabled separately, and multi-item operations can play
        /// either once for the whole batch or once for every successful item.
        /// </summary>
        private sealed class SellSoundGate
        {
            private readonly bool _enabled;
            private readonly bool _playPerItem;
            private bool _played;

            public SellSoundGate(bool enabled)
            {
                _enabled = enabled;
                _playPerItem = Plugin.PlaySellSoundPerItem;
            }

            public void OnResult(IResult result)
                => OnResult(result != null && result.Succeed);

            public void OnResult(bool succeeded)
            {
                if (!_enabled || !succeeded) return;

                if (!_playPerItem)
                {
                    if (_played) return;
                    _played = true;
                }

                Singleton<GUISounds>.Instance.PlayUISound(EUISoundType.TradeOperationComplete);
            }
        }

        private static bool IsMultiSelectActive()
        {
            return Plugin.EnableUIFixesIntegration && MultiSelect.Count > 0;
        }

        internal static List<Item> GetItemsToSell(Item item)
        {
            if (item == null) return new List<Item>();
            if (!Plugin.EnableUIFixesIntegration) return new List<Item> { item };
            if (MultiSelect.Count > 0) return MultiSelect.Items.ToList();
            return new List<Item> { item };
        }

        public static void ConfirmWindow(Action callback, string source, int count, int? totalPrice = null, int? fee = null)
        {
            if (!Plugin.ShowConfirmationDialog) { callback(); return; }

            var itemUiContext = ItemUiContext.Instance;
            if (itemUiContext == null) { callback(); return; }

            string baseMsg = count == 1
                ? $"Are you sure you want to sell this item {source}?".Localized()
                : $"Are you sure you want to sell {count} items {source}?".Localized();

            string message;
            if (totalPrice.HasValue && fee.HasValue && fee.Value > 0)
            {
                message = $"{baseMsg}\n\nListing Fee: {PriceFormat.Format(fee.Value)}\nNet Profit: {PriceFormat.Format(totalPrice.Value - fee.Value)}";
            }
            else if (totalPrice.HasValue)
            {
                message = $"{baseMsg}\n\n{PriceFormat.Format(totalPrice.Value)}";
            }
            else
            {
                message = baseMsg;
            }

            itemUiContext.ShowMessageWindow(message, callback, () => { }, null, 0f, false, TextAlignmentOptions.Center);
        }
    }
}
