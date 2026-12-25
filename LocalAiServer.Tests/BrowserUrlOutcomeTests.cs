using System;
using LocalAiServer.Services;
using Xunit;

namespace LocalAiServer.Tests;

public sealed class BrowserUrlOutcomeTests
{
    private static readonly Uri Requested = new("https://example.test/search?q=konosuba");

    [Fact]
    public void StaleSameHostPathOrQuery_DoesNotPassNormalizedFullUriReadback()
    {
        var stalePath = "https://example.test/other?q=konosuba";
        var staleQuery = "https://example.test/search?q=olds";

        Assert.False(BrowserUrlVerifier.ReadbackMatchesRequested(stalePath, Requested));
        Assert.False(BrowserUrlVerifier.ReadbackMatchesRequested(staleQuery, Requested));
        Assert.True(BrowserUrlVerifier.ReadbackMatchesRequested("https://example.test/search?q=konosuba", Requested));
        Assert.True(BrowserUrlVerifier.ReadbackMatchesRequested("example.test/search?q=konosuba", Requested));
    }

    [Fact]
    public void Observe_DistinguishesExactRedirectWrongPageAndUnknown()
    {
        var exact = BrowserUrlVerifier.Observe("https://example.test/search?q=konosuba", Requested);
        var redirect = BrowserUrlVerifier.Observe("https://www.example.test/search?q=konosuba", Requested);
        var staleSameHostPath = BrowserUrlVerifier.Observe("https://example.test/browse/konosuba", Requested);
        var staleSameHostQuery = BrowserUrlVerifier.Observe("https://example.test/search?q=old", Requested);
        var wrong = BrowserUrlVerifier.Observe("https://login.other.test/consent", Requested);
        var unknown = BrowserUrlVerifier.Observe("", Requested);
        var unparseable = BrowserUrlVerifier.Observe("cat videos", Requested);

        Assert.Equal(BrowserAddressClass.Exact, exact.Class);
        Assert.True(exact.IsExact);
        Assert.Equal(BrowserAddressClass.Redirect, redirect.Class);
        Assert.True(redirect.IsRedirect);
        Assert.False(redirect.IsExact);
        Assert.Equal("https://www.example.test/search?q=konosuba", redirect.ObservedUri!.AbsoluteUri);
        // A different same-host path/query is NOT a verified redirect (host-only match rejected).
        Assert.Equal(BrowserAddressClass.WrongPage, staleSameHostPath.Class);
        Assert.False(staleSameHostPath.Verified);
        Assert.Equal(BrowserAddressClass.WrongPage, staleSameHostQuery.Class);
        Assert.False(staleSameHostQuery.Verified);
        Assert.Equal(BrowserAddressClass.WrongPage, wrong.Class);
        Assert.False(wrong.Verified);
        Assert.Equal(BrowserAddressClass.Unknown, unknown.Class);
        Assert.Null(unknown.Match);
        Assert.Equal(BrowserAddressClass.Unknown, unparseable.Class);
    }

    [Fact]
    public void UnknownReadback_CannotMutateTaskUri()
    {
        var current = new Uri("https://example.test/start");

        var update = BrowserTaskAddressPolicy.Apply(
            current, "", "", (_, _) => false, _ => true);

        Assert.False(update.AddressReadable);
        Assert.False(update.UriChanged);
        Assert.False(update.AcceptedAsTaskPage);
        Assert.Same(current, update.UpdatedUri);

        var nullUpdate = BrowserTaskAddressPolicy.Apply(
            current, null, "Some Title", (_, _) => false, _ => true);
        Assert.Same(current, nullUpdate.UpdatedUri);
    }

    [Fact]
    public void SameHostRedirectUpdate_UsesActualObservedFinalUri()
    {
        var current = new Uri("https://example.test/search?q=konosuba");

        var update = BrowserTaskAddressPolicy.Apply(
            current, "https://example.test/browse/konosuba", "", (_, _) => false, _ => true);

        Assert.True(update.AcceptedAsTaskPage);
        Assert.True(update.UriChanged);
        Assert.Equal("https://example.test/browse/konosuba", update.UpdatedUri!.AbsoluteUri);
    }

    [Fact]
    public void TrustedSelectedTab_AcceptsCrossHostObservedUri_ButBlockedOrUnreadableDoesNotMutate()
    {
        var current = new Uri("https://9anime.mov/");
        const string observed = "https://other-host.test/results?q=x";

        var trusted = BrowserTaskAddressPolicy.Apply(
            current, observed, "Search", (_, _) => false, _ => false, trustSelectedTab: true);
        Assert.True(trusted.AcceptedAsTaskPage);
        Assert.True(trusted.UriChanged);
        Assert.Equal(observed, trusted.UpdatedUri!.AbsoluteUri);

        var untrusted = BrowserTaskAddressPolicy.Apply(
            current, observed, "Search", (_, _) => false, _ => false, trustSelectedTab: false);
        Assert.False(untrusted.AcceptedAsTaskPage);
        Assert.Same(current, untrusted.UpdatedUri);

        var blocked = BrowserTaskAddressPolicy.Apply(
            current, observed, "Search", (_, _) => true, _ => false, trustSelectedTab: true);
        Assert.False(blocked.AcceptedAsTaskPage);
        Assert.Same(current, blocked.UpdatedUri);

        var unreadable = BrowserTaskAddressPolicy.Apply(
            current, "", "Search", (_, _) => false, _ => false, trustSelectedTab: true);
        Assert.False(unreadable.AcceptedAsTaskPage);
        Assert.False(unreadable.UriChanged);
        Assert.Same(current, unreadable.UpdatedUri);

        var same = BrowserTaskAddressPolicy.Apply(
            current, current.AbsoluteUri, "Search", (_, _) => false, _ => false, trustSelectedTab: true);
        Assert.True(same.AcceptedAsTaskPage);
        Assert.False(same.UriChanged);
    }

    [Fact]
    public void SameTitleSameHostPathNavigation_IsVerifiedFromFullUris_NotTitle()
    {
        var before = "https://example.test/search?q=konosuba";
        var after = "https://example.test/results?q=konosuba";

        var outcome = BrowserNavigationEvaluator.Evaluate(
            before, after, new Uri(before), "Search - Site", "Search - Site", screenChanged: false);

        Assert.True(outcome.NavigationVerified);
        Assert.False(outcome.TitleChangedHint);
        Assert.True(BrowserUrlVerifier.FullUriChanged(before, after));
    }

    [Fact]
    public void TitleOnlyOrPixelOnlyChanges_DoNotVerifyNavigation()
    {
        var same = "https://example.test/search?q=konosuba";

        var titleOnly = BrowserNavigationEvaluator.Evaluate(
            same, same, new Uri(same), "Old title", "New title", screenChanged: false);
        var pixelOnly = BrowserNavigationEvaluator.Evaluate(
            same, same, new Uri(same), "Same", "Same", screenChanged: true);

        Assert.False(titleOnly.NavigationVerified);
        Assert.True(titleOnly.TitleChangedHint); // hint only
        Assert.False(pixelOnly.NavigationVerified);
        Assert.True(pixelOnly.ScreenChangedHint == true);
    }

    [Fact]
    public void TypingOnlyChangesAndBlockedSubmits_CannotVerifyProgress()
    {
        var submitCall = new ToolCall("1", "type_text", "{\"text\":\"konosuba\",\"submit\":true}");
        var typingOnlyPixels = new ToolResult(
            "Typed and pressed Enter", ScreenChanged: true, Navigated: true, Settled: true,
            InputApplied: true, SubmitAttempted: false, SubmitBlocked: true);

        Assert.False(ChatClient.IsActionSemanticallyVerified(submitCall, typingOnlyPixels));
        Assert.False(ChatClient.IsProgressCall(submitCall, typingOnlyPixels, new System.Collections.Generic.Dictionary<int, string>()));

        var blockedEnter = new ToolResult(
            "Blocked", ScreenChanged: true, Settled: true,
            InputApplied: true, SubmitAttempted: false, SubmitBlocked: true);
        Assert.False(ChatClient.IsActionSemanticallyVerified(submitCall, blockedEnter));

        // Only the semantic dispatched submit verifies; title/pixel hints never do.
        var verifiedSubmit = new ToolResult(
            "Submitted", ScreenChanged: false, Settled: false,
            InputApplied: true, SubmitAttempted: true, SubmitBlocked: false);
        Assert.True(ChatClient.IsActionSemanticallyVerified(submitCall, verifiedSubmit));
        Assert.True(ChatClient.IsProgressCall(submitCall, verifiedSubmit, new System.Collections.Generic.Dictionary<int, string>()));

        var open = new ToolCall("2", "open_url", "{\"url\":\"https://example.test/\"}");
        var titleOnlyOpen = new ToolResult("Opened", ScreenChanged: true, Navigated: true, Settled: true, AddressClass: "Unknown", AddressMatch: null);
        Assert.False(ChatClient.IsActionSemanticallyVerified(open, titleOnlyOpen));
        var unknownOpen = new ToolResult("Opened", AddressClass: "Unknown", AddressMatch: null, ScreenChanged: true, Settled: true, NavigationVerified: true);
        Assert.False(ChatClient.IsProgressCall(open, unknownOpen, new System.Collections.Generic.Dictionary<int, string>()));
        // A wrong-page navigation has NavigationVerified=true (URI changed) but must NOT
        // count as a verified open_url.
        var wrongPageOpen = new ToolResult(
            "WARNING: address does not match", AddressClass: "WrongPage", AddressMatch: false,
            NavigationVerified: true, Dispatched: true, ScreenChanged: true, Settled: true);
        Assert.False(ChatClient.IsActionSemanticallyVerified(open, wrongPageOpen));
        Assert.False(ChatClient.IsProgressCall(open, wrongPageOpen, new System.Collections.Generic.Dictionary<int, string>()));
        var exactOpen = new ToolResult("Opened", AddressClass: "Exact", AddressMatch: true, ScreenChanged: false, Settled: false);
        Assert.True(ChatClient.IsProgressCall(open, exactOpen, new System.Collections.Generic.Dictionary<int, string>()));
        var redirectOpen = new ToolResult("Opened", AddressClass: "Redirect", AddressMatch: false, NavigationVerified: true, Dispatched: true);
        Assert.True(ChatClient.IsActionSemanticallyVerified(open, redirectOpen));
        Assert.True(ChatClient.IsProgressCall(open, redirectOpen, new System.Collections.Generic.Dictionary<int, string>()));
    }
}
