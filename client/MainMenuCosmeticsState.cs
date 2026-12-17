using System;
using System.Collections.Generic;
using System.Globalization;
using MessagePack;
using RustToDust.Core;
using RustToDust.Net;

namespace RustToDust.Client;

/// <summary>
/// Pure .NET display projection for the MainMenu CUSTOMIZE RIG Bifrost cosmetics section.
/// Compiled into both <c>RustToDust.Client</c> and <c>RustToDust.Tests</c>.
/// </summary>
public readonly record struct MainMenuCosmeticsState(
    string SelectionSummary,
    bool ShowSelectionOwned,
    bool ShowSelectionUnowned,
    string AccountSummary,
    string LinkButtonText,
    bool IsLinked,
    bool CanNetworkAction,
    bool ShowIdleActions,
    bool ShowClaimPanel,
    string ClaimCodeText,
    string ClaimUrlText,
    string AuthStatus,
    bool ShowAuthInfo,
    bool ShowAuthError)
{
    public const int MemberCount = 14;

    public static readonly string[] SchemaMembers =
    {
        "cos_selection_summary",
        "show_cos_sel_owned",
        "show_cos_sel_unowned",
        "cos_account_summary",
        "cos_link_btn_text",
        "cos_is_linked",
        "cos_can_network_action",
        "show_cos_idle_actions",
        "show_cos_claim_panel",
        "cos_claim_code_text",
        "cos_claim_url_text",
        "cos_auth_status",
        "show_cos_auth_info",
        "show_cos_auth_error"
    };

    public static MainMenuCosmeticsState Build(CosmeticEntitlementSnapshot? snapshot, CosmeticLoadout? loadout)
    {
        CosmeticEntitlementSnapshot snap = snapshot ?? CosmeticEntitlementSnapshot.Empty;
        CosmeticLoadout safeLoadout = CosmeticCatalog.Sanitize(loadout);

        (string selSummary, bool hasUnowned) = BuildSelectionSummary(snap, safeLoadout);

        string accountSummary;
        if (snap.IsLinked)
        {
            string acct = string.IsNullOrWhiteSpace(snap.AccountName)
                ? "Linked Account"
                : snap.AccountName.Trim();
            string bal = snap.BalanceCultCoin.HasValue
                ? $"{snap.BalanceCultCoin.Value.ToString(CultureInfo.InvariantCulture)} CC"
                : "-- CC";
            accountSummary = $"Bifrost: {acct} · {bal} · {snap.VerifiedSkuIds.Count}/{CosmeticCatalog.All.Count} owned";
        }
        else if (!snap.NetworkEnabled || string.IsNullOrEmpty(snap.BifrostBaseUrl))
        {
            accountSummary = "Bifrost offline — Solo unlocked; online uses stock";
        }
        else
        {
            accountSummary = "Bifrost not linked — Solo unlocked; link for online";
        }

        bool hasClaim = snap.ActiveClaim is not null;
        string claimCode = snap.ActiveClaim is { } c ? $"CODE: {c.UserCode}" : string.Empty;
        string claimUrl = snap.ActiveClaim is { } c2 ? c2.VerificationUrl : string.Empty;

        string authStatus = snap.StatusMessage ?? string.Empty;
        bool hasAuthStatus = !string.IsNullOrEmpty(authStatus);

        return new MainMenuCosmeticsState(
            SelectionSummary: selSummary,
            ShowSelectionOwned: !hasUnowned,
            ShowSelectionUnowned: hasUnowned,
            AccountSummary: accountSummary,
            LinkButtonText: snap.IsLinked ? "REFRESH" : "LINK BIFROST",
            IsLinked: snap.IsLinked,
            CanNetworkAction: snap.NetworkEnabled && !string.IsNullOrEmpty(snap.BifrostBaseUrl),
            ShowIdleActions: !hasClaim,
            ShowClaimPanel: hasClaim,
            ClaimCodeText: claimCode,
            ClaimUrlText: claimUrl,
            AuthStatus: authStatus,
            ShowAuthInfo: hasAuthStatus && !snap.StatusIsError,
            ShowAuthError: hasAuthStatus && snap.StatusIsError);
    }

    public static string FormatPrice(long eurCents, long priceCoins, long usdCentsApprox)
    {
        double eur = eurCents / 100.0;
        double usd = usdCentsApprox / 100.0;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"€{eur:F2} ({priceCoins} CC / ~${usd:F2})");
    }

    public static void WriteMembers(ref MessagePackWriter w, in MainMenuCosmeticsState state)
    {
        w.Write(state.SelectionSummary);
        w.Write(state.ShowSelectionOwned);
        w.Write(state.ShowSelectionUnowned);
        w.Write(state.AccountSummary);
        w.Write(state.LinkButtonText);
        w.Write(state.IsLinked);
        w.Write(state.CanNetworkAction);
        w.Write(state.ShowIdleActions);
        w.Write(state.ShowClaimPanel);
        w.Write(state.ClaimCodeText);
        w.Write(state.ClaimUrlText);
        w.Write(state.AuthStatus);
        w.Write(state.ShowAuthInfo);
        w.Write(state.ShowAuthError);
    }

    private static (string Summary, bool HasUnowned) BuildSelectionSummary(
        CosmeticEntitlementSnapshot snap,
        CosmeticLoadout loadout)
    {
        if (loadout.IsEmpty)
        {
            return ("Selected: Stock Rig — free in Solo & Online", false);
        }

        var selected = new List<CosmeticDef>(4);
        AddIfSelected(selected, loadout.LiveryId);
        AddIfSelected(selected, loadout.DorsalBoltOnId);
        AddIfSelected(selected, loadout.ShoulderBoltOnId);
        AddIfSelected(selected, loadout.PodAccentId);

        if (selected.Count == 0)
        {
            return ("Selected: Stock Rig — free in Solo & Online", false);
        }

        int ownedCount = 0;
        int unownedCount = 0;
        long totalEurCents = 0;
        long totalCoins = 0;
        long totalUsdCents = 0;
        bool allPriced = snap.Catalog is not null;

        for (int i = 0; i < selected.Count; i++)
        {
            CosmeticDef def = selected[i];
            bool isOwned = snap.IsLinked && snap.VerifiedSkuIds.Contains(def.ShortId);
            if (isOwned)
            {
                ownedCount++;
            }
            else
            {
                unownedCount++;
            }

            if (snap.Catalog is not null &&
                snap.Catalog.ByShortId.TryGetValue(def.ShortId, out BifrostCatalogItem? catItem))
            {
                totalEurCents += catItem.EurCents;
                totalCoins += catItem.PriceCoins;
                totalUsdCents += catItem.UsdCentsApprox;
            }
            else
            {
                allPriced = false;
            }
        }

        string ownershipTag = unownedCount == 0
            ? "[OWNED]"
            : snap.IsLinked
                ? $"Solo-only ({unownedCount} unowned online)"
                : $"Solo-only ({unownedCount} unowned — link Bifrost)";

        string priceText = allPriced
            ? FormatPrice(totalEurCents, totalCoins, totalUsdCents)
            : "Pricing offline";

        string prefix = selected.Count == 1
            ? selected[0].DisplayName
            : $"{selected.Count} items ({ownedCount}/{selected.Count} owned)";

        return ($"{prefix} · {ownershipTag} · {priceText}", unownedCount > 0);
    }

    private static void AddIfSelected(List<CosmeticDef> list, string? id)
    {
        if (!string.IsNullOrEmpty(id) && CosmeticCatalog.ById.TryGetValue(id, out CosmeticDef? def))
        {
            list.Add(def);
        }
    }
}
