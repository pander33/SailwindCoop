using System;
using System.IO;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

internal static class SocialAndConnectTests
{
    public static void Run(Action<string, Action> test, Action<bool, string> assert, string tempDir)
    {
        test("splash detector ignores walking and shallow wading, triggers on deck jump or fast fall with cooldown", () => {
            var sd = new SplashDetector();
            float intensity;
            assert(!sd.Advance(false, StepGround.Wood, 0f, 0.05f, out intensity), "initial sample triggered");
            assert(!sd.Advance(false, StepGround.Wood, 0f, 0.05f, out intensity), "wood walk triggered");
            assert(!sd.Advance(true, StepGround.Wood, 0f, 0.05f, out intensity), "shallow wade from grounded wood triggered");

            sd.Reset();
            assert(!sd.Advance(false, StepGround.None, -0.5f, 0.05f, out _), "initial airborne sample triggered");
            assert(!sd.Advance(false, StepGround.None, -3.5f, 0.16f, out _), "airborne before water triggered");
            assert(sd.Advance(true, StepGround.None, -4.5f, 0.02f, out intensity) && intensity >= 0.25f && intensity <= 1f,
                "airborne drop into water did not splash");
            assert(!sd.Advance(false, StepGround.None, 0f, 0.10f, out _), "exit triggered splash");
            assert(!sd.Advance(true, StepGround.None, -5.0f, 0.10f, out _), "cooldown did not suppress rapid splash");

            sd.Reset();
            sd.Advance(false, StepGround.Wood, 0f, 0.02f, out _);
            sd.Advance(false, StepGround.None, -2.5f, 0.05f, out _);
            assert(sd.Advance(true, StepGround.None, -2.5f, 0.02f, out intensity) && intensity > 0.25f,
                "high downward velocity drop did not splash");
        });

        test("host bookmarks save atomically, escape pipe names, pin first, and cap recent/pinned counts", () => {
            string bmPath = Path.Combine(tempDir, "hosts.txt");
            var bm = new HostBookmarks();
            for (int i = 1; i <= 7; i++)
            {
                var t = new JoinTarget(JoinTransport.Lan, "192.168.1." + i, 7777, "P");
                bm.RecordSuccess(t, "Host|Name\\" + i, 1000 + i, bmPath);
            }
            var snap = bm.Snapshot();
            assert(snap.Length == HostBookmarks.MaxRecent, "unpinned count exceeded cap: " + snap.Length);
            assert(snap[0].HostName == "Host|Name\\7", "newest host was not first: " + snap[0].HostName);

            assert(bm.TogglePin(JoinTransport.Lan, "192.168.1.3", 7777, bmPath), "failed to pin entry");
            bm.RecordSuccess(new JoinTarget(JoinTransport.Steam, "76561198000000001", 0, "P"), "Captain Steam", 2000, bmPath);

            var reloaded = new HostBookmarks();
            reloaded.Load(bmPath);
            var list = reloaded.Snapshot();
            assert(list.Length == 6, "expected 1 pinned + 5 recent, got " + list.Length);
            assert(list[0].Pinned && list[0].Address == "192.168.1.3", "pinned host was not sorted first");
            assert(list[1].Transport == JoinTransport.Steam && list[1].HostName == "Captain Steam", "steam recent lost");

            for (int i = 1; i <= 6; i++)
            {
                var st = new JoinTarget(JoinTransport.Steam, "7656119800000001" + i, 0, "P");
                reloaded.RecordSuccess(st, "S" + i, 3000 + i, bmPath);
                reloaded.TogglePin(JoinTransport.Steam, st.Address, 0, bmPath);
            }
            int pinnedCount = 0;
            bool oldStillPresent = false;
            foreach (var e in reloaded.Snapshot())
            {
                if (e.Pinned) pinnedCount++;
                if (e.Address == "192.168.1.3") oldStillPresent = true;
            }
            assert(pinnedCount == HostBookmarks.MaxPinned, "pinned cap failed: " + pinnedCount);
            assert(!oldStillPresent, "oldest evicted pin should drop behind newer recent entries");
            assert(reloaded.Remove(JoinTransport.Steam, "76561198000000016", 0, bmPath), "remove returned false");
            var afterRemove = new HostBookmarks();
            afterRemove.Load(bmPath);
            assert(!afterRemove.Remove(JoinTransport.Steam, "76561198000000016", 0), "removed entry returned after load");
        });

        test("auto-reconnect refuses kicks/rejects and schedules bounded timed retries on link drops", () => {
            assert(!AutoReconnectController.ShouldAutoReconnect(true, true, false, false, "You were removed by the host", ""),
                "armed on host kick");
            assert(!AutoReconnectController.ShouldAutoReconnect(true, true, true, false, "", ""),
                "armed on user disconnect");
            assert(!AutoReconnectController.ShouldAutoReconnect(true, true, false, true, "", "Protocol mismatch"),
                "armed on reject");
            assert(!AutoReconnectController.ShouldAutoReconnect(true, false, false, false, "", "Timeout"),
                "armed when never in session");
            assert(AutoReconnectController.ShouldAutoReconnect(true, true, false, false, "", "Timeout"),
                "did not arm on mid-session timeout");

            var ac = new AutoReconnectController();
            var target = new JoinTarget(JoinTransport.Lan, "192.168.0.5", 7777, "Crew");
            ac.Arm(target, 2, 5f, 10.0);
            assert(ac.Active && ac.SecondsRemaining(11.2) == 4, "countdown wrong");
            JoinTarget next;
            assert(!ac.Tick(14.9, out next), "fired early");
            assert(ac.Tick(15.0, out next) && next.SameHost(target) && ac.Attempt == 1 && ac.WaitingForResult, "first attempt failed");
            assert(ac.OnAttemptFailed(16.0) && !ac.WaitingForResult, "stopped after attempt 1");
            ac.TriggerNow(17.0);
            assert(ac.SecondsRemaining(17.0) == 0 && ac.Tick(17.0, out _) && ac.Attempt == 2, "TriggerNow did not run immediately");
            assert(!ac.OnAttemptFailed(18.0) && !ac.Active, "did not exhaust after MaxAttempts");

            ac.Arm(target, 3, 5f, 20.0);
            ac.Cancel();
            assert(!ac.Active, "cancel did not clear active state");
        });

        test("connection hints classify LAN, VPN, public IP, Steam, and skip protocol mismatches", () => {
            var lan = ConnectionHints.Explain(JoinTransport.Lan, "192.168.1.42", 7777, "Connection timed out", "", true);
            assert(lan.Text.IndexOf("Firewall", StringComparison.OrdinalIgnoreCase) >= 0 && lan.SuggestSteam, "LAN hint wrong");

            var vpn = ConnectionHints.Explain(JoinTransport.Lan, "172.18.0.1", 7777, "Connection failed", "", true);
            assert(vpn.Text.IndexOf("VPN", StringComparison.OrdinalIgnoreCase) >= 0 && vpn.SuggestSteam, "VPN hint wrong");

            var pub = ConnectionHints.Explain(JoinTransport.Lan, "93.184.216.34", 7777, "Connection timed out", "", true);
            assert(pub.Text.IndexOf("NAT", StringComparison.OrdinalIgnoreCase) >= 0 && pub.SuggestSteam, "public NAT hint wrong");

            var steamFriends = ConnectionHints.Explain(JoinTransport.Steam, "76561198000000001", 0, "Not a friend", "", true);
            assert(steamFriends.Text.IndexOf("Friends only", StringComparison.OrdinalIgnoreCase) >= 0, "Steam friends hint wrong");

            var mismatch = ConnectionHints.Explain(JoinTransport.Lan, "192.168.1.42", 7777, "Protocol mismatch", "", true);
            assert(string.IsNullOrEmpty(mismatch.Text) && !mismatch.SuggestSteam, "redundant hint shown for protocol mismatch");
        });

        test("update version check parses GitHub latest JSON and compares semver cleanly", () => {
            string json = "{\"tag_name\":\"v0.13.0\",\"html_url\":\"https://github.com/pander33/SailwindCoop/releases/tag/v0.13.0\"}";
            string ver, url;
            assert(UpdateVersionCheck.TryParseGitHubRelease(json, out ver, out url) && ver == "0.13.0" && url.EndsWith("v0.13.0"),
                "valid release JSON failed parse");
            assert(UpdateVersionCheck.IsNewer("0.12.2", "0.13.0"), "0.13.0 should be newer than 0.12.2");
            assert(!UpdateVersionCheck.IsNewer("0.12.2", "0.12.2"), "equal version treated as newer");
            assert(!UpdateVersionCheck.IsNewer("0.12.2", "0.12.1"), "older version treated as newer");

            string authorFirstJson = "{\"author\":{\"html_url\":\"https://github.com/pander33\"},\"tag_name\":\"v0.13.1\",\"html_url\":\"https://github.com/pander33/SailwindCoop/releases/tag/v0.13.1\"}";
            assert(UpdateVersionCheck.TryParseGitHubRelease(authorFirstJson, out ver, out url) &&
                   ver == "0.13.1" && url.EndsWith("/releases/tag/v0.13.1"),
                "author html_url shadowed release URL");

            string badUrl = "{\"tag_name\":\"v0.13.0\",\"html_url\":\"https://evil.example.com/release\"}";
            assert(!UpdateVersionCheck.TryParseGitHubRelease(badUrl, out _, out _), "non-github URL accepted");
        });

        test("sit geometry chooses bench vs deck facing, full seated eye height, and pelvis drop cleanly", () => {
            bool flip, ledge;

            SitGeometry.ChooseSeatFacing(false, false, false, false, out flip, out ledge);
            assert(!flip && !ledge, "open deck should keep forward and not mark ledge");

            SitGeometry.ChooseSeatFacing(false, false, true, false, out flip, out ledge);
            assert(flip && !ledge, "deck against wall should face away from wall");

            SitGeometry.ChooseSeatFacing(false, true, true, false, out flip, out ledge);
            assert(flip && ledge, "bench approached from deck should flip toward deck and mark ledge");

            SitGeometry.ChooseSeatFacing(true, false, false, false, out flip, out ledge);
            assert(!flip && ledge, "dock edge looking out should stay facing forward and mark ledge");

            SitGeometry.ChooseSeatFacing(true, true, false, false, out flip, out ledge);
            assert(!flip && ledge, "open thwart/gunwale should keep look facing and mark ledge");

            SitGeometry.ChooseSeatFacing(true, true, true, false, out flip, out ledge);
            assert(flip && ledge, "thwart with wall ahead should flip back and mark ledge");

            float standH = 0.85f;
            float deckH = SitGeometry.ComputeSeatedHeadHeight(standH, 0.60f, false);
            float ledgeH = SitGeometry.ComputeSeatedHeadHeight(standH, 0.60f, true);
            assert(deckH < standH - 0.60f && deckH > -0.2f && deckH < 0.25f, "deck eye height out of range: " + deckH);
            assert(ledgeH > deckH && ledgeH < standH - 0.60f, "ledge eye height wrong: " + ledgeH);
            assert(SitGeometry.ComputeSeatedHeadHeight(0.50f, 0.60f, false) <= 0.05f, "low standing clamp failed");

            assert(Math.Abs(SitGeometry.ComputeSitDrop(0.90f) - 0.79f) < 0.001f, "hip drop wrong");
            assert(Math.Abs(SitGeometry.ComputeSitDrop(0f) - 0.78f) < 0.001f, "zero hip fallback wrong");
            assert(Math.Abs(SitGeometry.ComputeSitDrop(float.NaN) - 0.78f) < 0.001f, "NaN hip fallback wrong");
        });
    }
}
