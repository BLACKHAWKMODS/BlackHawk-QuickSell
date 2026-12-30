using EFT;
using EFT.InventoryLogic;
using EFT.Trading;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace QuickSell.Patches
{
    /// <summary>
    /// Loads SPT 5 trader supply data and selects the best available trader offer.
    /// SPT 5 uses IEftSession.GetSupplyData; RefreshAssortment alone does not populate the
    /// _supplyData used by Trader.GetUserItemPrice.
    /// </summary>
    internal static class TraderService
    {
        private const string RoubleCurrencyId = "5449016a4bdc2d6f028b456f";
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

        private static Trader[] _traders;
        private static readonly HashSet<IntPtr> SupplyLoading = new();
        private static readonly Dictionary<IntPtr, DateTime> RetryAfter = new();

        private static IEftSession _pendingSaleSession;
        private static readonly Dictionary<string, Action> PendingSales = new(StringComparer.Ordinal);

        public static void Reset()
        {
            _traders = null;
            SupplyLoading.Clear();
            RetryAfter.Clear();
            PendingSales.Clear();
            _pendingSaleSession = null;
        }

        /// <summary>
        /// SPT 5 exposes which traders are actually unlocked through Trader.Info.Available.
        /// AvailableInRaid is not the correct filter for a trader's menu price list.
        /// </summary>
        public static Trader[] GetTraders(IEftSession session)
        {
            if (session?.Traders == null) return Array.Empty<Trader>();

            var current = session.Traders
                .Where(trader => trader != null && trader.Info != null && trader.Info.Available)
                .ToArray();

            // Do not permanently cache the startup window before traders have been populated.
            if (current.Length == 0)
            {
                _traders = current;
                return _traders;
            }

            bool same = _traders != null && _traders.Length == current.Length;
            if (same)
            {
                for (int i = 0; i < current.Length; i++)
                {
                    if (_traders[i] == null || current[i] == null ||
                        _traders[i].Pointer != current[i].Pointer)
                    {
                        same = false;
                        break;
                    }
                }
            }

            if (same) return _traders;

            _traders = current;

            // SPT 5 can recreate the managed wrappers after a raid. Track native object pointers
            // and discard load/retry state for traders that no longer belong to this session.
            var livePointers = new HashSet<IntPtr>(current.Select(trader => trader.Pointer));
            SupplyLoading.RemoveWhere(pointer => !livePointers.Contains(pointer));
            foreach (var pointer in RetryAfter.Keys.Where(pointer => !livePointers.Contains(pointer)).ToList())
                RetryAfter.Remove(pointer);

            TooltipPatch.Invalidate();
            Plugin.PublishTraderList(_traders.Select(trader => trader.LocalizedName));
            return _traders;
        }

        /// <summary>
        /// Starts a real SPT 5 supply-data request for each unlocked trader that does not yet
        /// have the price table required by GetUserItemPrice.
        /// </summary>
        public static void EnsureAssortment(IEftSession session, Trader trader)
        {
            if (session == null || trader == null || trader.Info == null || !trader.Info.Available)
                return;

            if (trader._supplyData != null) return;

            IntPtr pointer = trader.Pointer;
            if (SupplyLoading.Contains(pointer)) return;
            if (RetryAfter.TryGetValue(pointer, out var retryAt) && DateTime.UtcNow < retryAt)
                return;

            SupplyLoading.Add(pointer);
            _ = FetchSupplyData(session, trader, pointer);
        }

        private static async Task FetchSupplyData(IEftSession session, Trader trader, IntPtr pointer)
        {
            try
            {
                // SPT 5 returns an IL2CPP Task. Poll it on the Unity runner, then marshal the
                // assignment back to the main thread because trader objects are IL2CPP objects.
                var result = await MainThread.Await(session.GetSupplyData(trader.Id)).ConfigureAwait(false);

                MainThread.Post(() =>
                {
                    SupplyLoading.Remove(pointer);

                    if (result != null && result.Succeed && result.Value != null)
                    {
                        if (trader._supplyData == null)
                            trader._supplyData = result.Value;

                        RetryAfter.Remove(pointer);
                        TooltipPatch.Invalidate();
                        HoverPriceCache.OnTraderSupplyLoaded();

                        if (Plugin.DebugLogging)
                            Plugin.DebugLog($"TRADER supply loaded name={trader.LocalizedName} id={trader.Id}");
                    }
                    else
                    {
                        RetryAfter[pointer] = DateTime.UtcNow + RetryDelay;
                        Plugin.LogSource?.LogWarning(
                            $"QuickSell: SPT returned no supply data for trader {trader.Id}; retrying in {RetryDelay.TotalSeconds:0}s.");
                        HoverPriceCache.OnTraderSupplyLoadFailed();
                    }
                });
            }
            catch (Exception ex)
            {
                MainThread.Post(() =>
                {
                    SupplyLoading.Remove(pointer);
                    RetryAfter[pointer] = DateTime.UtcNow + RetryDelay;
                    Plugin.LogSource?.LogWarning(
                        $"QuickSell: failed to load supply data for trader {trader.Id}: {ex.Message}");
                    HoverPriceCache.OnTraderSupplyLoadFailed();
                });
            }
        }

        public static void EnsureAllAssortments(IEftSession session)
        {
            var traders = GetTraders(session);
            foreach (var trader in traders)
                EnsureAssortment(session, trader);
        }

        /// <summary>
        /// True while one or more trader supply-data requests are still in flight.
        /// A failed request is not treated as an endless load; its retry is rate-limited.
        /// </summary>
        public static bool AssortmentsLoading(IEftSession session)
        {
            foreach (var trader in GetTraders(session))
            {
                if (trader != null && trader._supplyData == null && SupplyLoading.Contains(trader.Pointer))
                    return true;
            }

            return false;
        }

        public static bool QueueUntilAssortmentsReady(IEftSession session, Item item, Action action)
        {
            if (session == null || item == null || action == null || !AssortmentsLoading(session))
                return false;

            if (!ReferenceEquals(_pendingSaleSession, session))
            {
                PendingSales.Clear();
                _pendingSaleSession = session;
            }

            var itemId = item.Id.ToString();
            if (!PendingSales.ContainsKey(itemId))
            {
                PendingSales[itemId] = action;
                Utils.SendNotification("Trader prices are still loading. QuickSell has queued the sale.");
            }

            return true;
        }

        /// <summary>Resumes queued sales once all in-flight supply requests have completed.</summary>
        public static void ProcessPendingSales()
        {
            if (PendingSales.Count == 0) return;

            var session = _pendingSaleSession;
            if (session == null)
            {
                PendingSales.Clear();
                _pendingSaleSession = null;
                return;
            }

            EnsureAllAssortments(session);
            if (AssortmentsLoading(session)) return;

            var actions = PendingSales.Values.ToArray();
            PendingSales.Clear();
            _pendingSaleSession = null;

            foreach (var action in actions)
            {
                try { action?.Invoke(); }
                catch (Exception ex)
                {
                    Plugin.LogSource?.LogWarning($"QuickSell: queued trader sale failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Finds the highest-paying unlocked trader. SPT 5's ItemPrice includes its own currency;
        /// convert only for comparison, but return the exact amount in that trader's currency for
        /// IEftSession.ConfirmSell.
        /// </summary>
        public static bool TryGetBestOffer(Item item, IEftSession session, out Trader bestTrader, out int bestPrice)
        {
            bestTrader = null;
            bestPrice = 0;

            if (item == null || session == null) return false;

            var traders = GetTraders(session);
            if (traders.Length == 0)
                return false;

            double bestRoubles = 0d;

            foreach (var trader in traders)
            {
                if (trader == null || trader._supplyData == null ||
                    Plugin.IsBlacklisted(trader.LocalizedName, trader.Id))
                    continue;

                try
                {
                    var offer = trader.GetUserItemPrice(item);
                    if (offer == null || !offer.HasValue)
                    {
                        if (Plugin.DebugLogging)
                            Plugin.DebugLog($"TRADER no-offer trader={trader.LocalizedName} item={item.StringTemplateId}");
                        continue;
                    }

                    var itemPrice = offer.Value;
                    if (itemPrice.Amount <= 0 ||
                        itemPrice.CurrencyId == null ||
                        !itemPrice.CurrencyId.HasValue)
                        continue;

                    string currencyId = itemPrice.CurrencyId.Value.ToString();
                    double currencyRate = 1d;

                    if (currencyId != RoubleCurrencyId &&
                        trader.CurrencyCourses != null &&
                        trader.CurrencyCourses.TryGetValue(currencyId, out var rate) &&
                        rate > 0d)
                    {
                        currencyRate = rate;
                    }

                    double comparablePrice = itemPrice.Amount * currencyRate;
                    if (bestTrader == null || comparablePrice > bestRoubles)
                    {
                        bestTrader = trader;
                        bestPrice = itemPrice.Amount;
                        bestRoubles = comparablePrice;

                        if (Plugin.DebugLogging)
                            Plugin.DebugLog($"TRADER candidate trader={trader.LocalizedName} amount={itemPrice.Amount} currency={currencyId} roubles={comparablePrice:0}");
                    }
                }
                catch (Exception ex)
                {
                    if (Plugin.DebugLogging)
                        Plugin.DebugLog($"TRADER price failed name={trader.LocalizedName} item={item.Id}: {ex.Message}");
                }
            }

            return bestTrader != null;
        }
    }
}
