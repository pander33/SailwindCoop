namespace SailwindCoop.Runtime
{
    // One instance per server preview. Native compact parchment has eight lines:
    // the LIVE/LAB+role header contains the native page number; six content lines
    // leave a full line of reserve, including on the last page with the Apply button.
    internal sealed class AdminRosterPreviewReview
    {
        private readonly string[] _pages;
        private int _reviewedThrough=-1;
        internal int PageIndex { get; private set; }
        internal int PageCount => _pages.Length;
        internal string FullText { get; }

        internal AdminRosterPreviewReview(string text)
        {
            FullText=AdminAuditText.Plain(text);
            _pages=AdminAuditText.Pages(FullText);
        }

        // Called only for the caption being constructed by the native menu.
        internal string RenderPage()
        {
            if(PageIndex==_reviewedThrough+1)_reviewedThrough=PageIndex;
            return _pages[PageIndex];
        }

        internal bool CanConfirm(int displayedPage)=>
            displayedPage==PageIndex && PageIndex==PageCount-1 && _reviewedThrough==PageIndex;

        internal bool Move(int displayedPage,int delta)
        {
            if(displayedPage!=PageIndex || _reviewedThrough<PageIndex || (delta!=-1 && delta!=1) ||
                PageIndex+delta<0 || PageIndex+delta>=PageCount)return false;
            PageIndex+=delta;
            return true;
        }
    }
}