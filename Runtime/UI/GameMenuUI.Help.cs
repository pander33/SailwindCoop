using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // Escape -> Co-op -> Help subpage, sharing its text with the 3D Co-op Guide scroll.
    internal sealed partial class GameMenuUI
    {
        private const int HelpBodyLines = 12;
        private const float HelpBodyY = 1.28f, HelpBodyScale = 0.0112f;

        private bool _helpOpen;
        private bool _helpLayout;
        private int _helpPageIndex;
        private int _joinedPageIndex;

        private Entry HelpEntry() => new Entry("Help", OpenHelpSubPage)
            .WithHint("Read the Co-op Guide pages and key controls");

        private void OpenHelpSubPage()
        {
#if EMBEDDED_HOST
            _window?.CloseHostSetup();
            _hostControlsOpen = false;
#endif
            PlayUiSound(UISounds.buttonClick);
            _typing = false;
            _crew.Close();
            _steamInvites = null;
            _helpOpen = true;
            _helpPageIndex = 0;
            Refresh();
        }

        private void CloseHelpSubPage()
        {
            PlayUiSound(UISounds.buttonBack);
            _helpOpen = false;
            _helpPageIndex = 0;
            Refresh();
        }

        private string BuildHelpSubPage(List<Entry> rows, out Entry primary)
        {
            CoopGuideContent.GuidePage[] pages = CoopGuideContent.BuildPages(CoopGuideScrollRenderer.CurrentKeys());
            _helpPageIndex = Math.Max(0, Math.Min(_helpPageIndex, pages.Length - 1));
            CoopGuideContent.GuidePage page = pages[_helpPageIndex];

            _heading = "Help";
            _breadcrumb = "Co-op › Help";
            _helpLayout = true;
            _rowsFromTop = false;
            SetPager(_helpPageIndex, pages.Length, delta =>
            {
                _helpPageIndex = Math.Max(0, Math.Min(_helpPageIndex + delta, pages.Length - 1));
                Refresh();
            });

            // Put Open full guide in the primary slot so the permanent native Back button is not duplicated
            // and the body text gets the full vertical parchment height.
            primary = new Entry("Open full guide", OpenFullGuideInBrowser);
            return page.FormatForMenu();
        }

        private void OpenFullGuideInBrowser()
        {
            PlayUiSound(UISounds.buttonClick);
            try { Application.OpenURL(CoopGuideContent.GuideUrl); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[CoopGuide] Failed to open full guide URL: " + e.Message); }
        }
    }
}
