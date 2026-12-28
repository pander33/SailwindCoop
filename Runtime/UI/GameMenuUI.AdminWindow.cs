using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private sealed class AdminWindowView
        {
            internal readonly AdminMenuScope Scope;
            internal readonly int Epoch;
            internal readonly AdminPage Page;
            internal readonly AdminPage[] Pages;
            internal readonly string Caption,World,Role,Heading;
            internal readonly Entry[] Entries,PlayerNavigation;
            internal readonly Entry Primary;
            internal readonly int PageIndex,PageCount;
            internal readonly Action<int> Step;
            internal readonly bool Typing,HasRecords,Preview;
            internal AdminWindowView(AdminMenuScope scope,int epoch,AdminPage page,AdminPage[] pages,string caption,
                string world,string role,string heading,Entry[] entries,Entry primary,int index,int count,Action<int> step,bool typing,bool preview,Entry[] playerNavigation)
            {
                Scope=scope;Epoch=epoch;Page=page;Pages=pages;Caption=caption;World=world;Role=role;Heading=heading;
                Entries=entries;Primary=primary;PageIndex=index;PageCount=count;Step=step;Typing=typing;Preview=preview;
                HasRecords=entries.Any(row=>row.AdminRecord);PlayerNavigation=playerNavigation??Array.Empty<Entry>();
            }
        }
        private sealed class AdminWindowCommand
        {
            internal AdminWindowView View;
            internal Action Run;
            internal bool AllowTyping;
        }

        private bool _adminWindowOpen,_adminWindowDirty,_adminWindowFault,_adminWindowFocusInput;
        private float _adminWindowNextRefresh;
        private int _adminWindowEscapeFrame=-1;
        private AdminWindowView _adminWindowView,_adminWindowDrawView;
        private AdminWindowCommand _adminWindowCommand;
        private bool _adminWindowCloseRequested,_adminWindowResetFocus;
        private Vector2 _adminWindowLeftScroll,_adminWindowRightScroll,_adminWindowCardScroll;
        internal bool AdminWindowOpen=>_adminWindowOpen;

        // The large surface is still opened from the stock Escape menu. Native StartMenu owns
        // its world/input hold; only the cloned 3D co-op parchment is hidden. There is never a
        // separate pause clock, native side panel, or F8 activation.
        private void OpenAdminWindowSurface()
        {
            _adminWindowOpen=true; _adminWindowDirty=true; _adminWindowFault=false;
            _adminWindowCloseRequested=false;_adminWindowCommand=null;_adminWindowView=_adminWindowDrawView=null;
            _adminWindowNextRefresh=0f;ResetAdminWindowScroll();
            _page.SetActive(false);
            if(!Physics.autoSyncTransforms)Physics.SyncTransforms();
            var client=_coop.Dedicated?.AdminWorkbench;
            var first=AdminPages.Where(p=>client?.HasAction(p.RequiredActionId)==true).OrderBy(p=>p.Section).FirstOrDefault();
            if(first!=null)OpenAdminLeaf(first);
        }

        private void ResetAdminWindowScroll() => _adminWindowLeftScroll=_adminWindowRightScroll=_adminWindowCardScroll=Vector2.zero;

        private void HideAdminWindowSurface()
        {
            if(!_adminWindowOpen)return;
            _adminWindowOpen=false;_adminWindowDirty=false;_adminWindowFault=false;_adminWindowFocusInput=false;
            _adminWindowView=_adminWindowDrawView=null;_adminWindowCommand=null;_adminWindowCloseRequested=false;
            _adminWindowResetFocus=true;
            ResetAdminWindowScroll();
        }

        private bool RestoreNativeAfterAdminWindow()
        {
            if(_place!=Place.World || _page==null || !GameState.playing || GameState.currentlyLoading ||
                !GameState.inCursorMenu || _coop.ReturningToMainMenu || _coop.HostThisGameTransitionVisible ||
                (_worldOpenedViaMenuPause && !GameMenuPause.HasOpenWorldMenu(_menu)))return false;
            _page.SetActive(true);
            if(!Physics.autoSyncTransforms)Physics.SyncTransforms();
            _refreshAt=0f;return true;
        }

        private void ReturnAdminWindowToCoop()
        {
            if(!_adminWindowOpen)return;
            CloseAdminTools();
            if(RestoreNativeAfterAdminWindow())Refresh();
            else ClosePage();
        }

        private bool AdminWindowHasPreview()=>_bodyPreview!=null || _spawnPreview!=null || _rosterPreview!=null ||
            _adminEnvPreview!=null || _editPreview!=Guid.Empty || _qPreview!=Guid.Empty || _supportReview!=null ||
            _spawnReceiptReview || _adminEnvReceiptReview || _supportDismissReview || _rosterDismissReview;

        private bool HandleAdminWindowEscape()
        {
            if(!_adminWindowOpen)return false;
            if(_adminWindowEscapeFrame==Time.frameCount || CoopKeybinds.SuppressGameplayInput)return true;
            _adminWindowEscapeFrame=Time.frameCount;
            if(_adminTypingSubmit!=null){EndAdminTyping();_adminWindowResetFocus=true;_adminWindowDirty=true;return true;}
            if(AdminWindowHasPreview()||CardFormActive)
            {
                BackAdminWindowContent();return true;
            }
            CloseAdminMenuToGame();return true;
        }

        private void BackAdminWindowContent()
        {
            if(!CheckAdminScope())return;
            if(_adminTypingSubmit!=null)EndAdminTyping();
            else if(_adminPage!=null)
            {
                try
                {
                    if(_adminPage.Back?.Invoke()!=true)
                    {
                        // Restart this leaf rather than navigating several nested native screens.
                        var page=_adminPage;OpenAdminLeaf(page);
                    }
                }
                catch(Exception e){Report(e);CloseAdminLeaf();}
            }
            ResetAdminWindowScroll();_adminWindowDirty=true;
        }

        private void QueueAdminWindowCommand(AdminWindowView view,Action run,bool allowTyping=false)
        {
            if(!_adminWindowOpen || view==null || run==null || _adminWindowCommand!=null)return;
            _adminWindowCommand=new AdminWindowCommand{View=view,Run=run,AllowTyping=allowTyping};
        }

        private void TickAdminWindow()
        {
            if(!_adminWindowOpen)return;
            RefreshAdminCapabilities();
            if(!CheckAdminScope())return;
            if(_adminWindowFault){ReturnAdminWindowToCoop();return;}
            if(_adminWindowCloseRequested){_adminWindowCloseRequested=false;CloseAdminMenuToGame();return;}
            var command=_adminWindowCommand;_adminWindowCommand=null;
            if(command!=null && ReferenceEquals(command.View,_adminWindowView) &&
                ReferenceEquals(command.View.Scope,_adminScope) && command.View.Epoch==_adminViewEpoch &&
                !CoopKeybinds.SuppressGameplayInput && (command.AllowTyping || _adminTypingSubmit==null) && CheckAdminScope())
            {
                try{command.Run();}
                catch(Exception e){Report(e);_adminNotice="This action could not be completed.";}
                _adminWindowDirty=true;
            }
            if(!_adminWindowOpen)return;
            if(!_adminWindowDirty&&Time.unscaledTime<_adminWindowNextRefresh)return;
            _adminWindowDirty=false;_adminWindowNextRefresh=Time.unscaledTime+.2f;
            BeginPage();
            var rows=new List<Entry>();
            string caption=BuildAdminTools(rows,out Entry primary);
            if(!_adminWindowOpen||!CheckAdminScope())return;
            // Same immutable scope/epoch fence as the old native buttons and server capability gate.
            GuardAdminEntries(rows,ref primary);
            var playerNavigation=BuildPlayerCardNavigation();
            if(playerNavigation.Count!=0){Entry unused=default;GuardAdminEntries(playerNavigation,ref unused);}
            var session=_coop.Dedicated;var grant=session.AdminWorkbench.Grant;
            if(grant==null)return;
            var pages=AdminPages.Where(p=>session.AdminWorkbench.HasAction(p.RequiredActionId)).ToArray();
            bool preview=AdminWindowHasPreview();
            _adminWindowView=new AdminWindowView(_adminScope,_adminViewEpoch,_adminPage,pages,caption,
                session.WorldId,(grant.IsLab?"LAB":"LIVE")+"  |  "+grant.Role,_heading,rows.ToArray(),primary,
                _pageIndex,_pageCount,_stepPage,_adminTypingSubmit!=null,preview,playerNavigation.ToArray());
        }

        private void SubmitAdminWindowText(AdminWindowView view)
        {
            if(CoopKeybinds.SuppressGameplayInput || _adminTypingSubmit==null || !ReferenceEquals(view.Scope,_adminScope) || view.Epoch!=_adminViewEpoch || !CheckAdminScope())return;
            var submit=_adminTypingSubmit;string value=CleanAdminInput(_adminTypedText,_adminTypingLimit);
            EndAdminTyping();_adminWindowResetFocus=true;submit(value);_adminWindowDirty=true;
        }

        private Entry AdminWindowRecord(Entry entry,string subtitle)
        {entry.AdminRecord=true;entry.AdminSubtitle=subtitle;return entry;}
        private Entry AdminWindowGroup(Entry entry,string group)
        {entry.AdminGroup=group;return entry;}

        // Cached IMGUI assets: no per-frame texture creation and no rich-text interpretation of
        // names, reasons, addresses or server captions. Draw only the view built during Update.
        private readonly List<Texture2D> _adminWindowTextures=new List<Texture2D>();
        private Texture2D _awBackdrop,_awPanel,_awCard,_awBorder;
        private GUIStyle _awTitle,_awText,_awSmall,_awHeading,_awButton,_awSelected,_awPrimary,_awDanger,_awRecord,_awField;
        private Texture2D AdminWindowTexture(Color color)
        {
            var t=new Texture2D(1,1){hideFlags=HideFlags.HideAndDontSave};
            t.SetPixel(0,0,color);t.Apply();_adminWindowTextures.Add(t);return t;
        }
        private void EnsureAdminWindowStyles()
        {
            if(_awTitle!=null)return;
            Color ink=new Color(.94f,.91f,.83f),muted=new Color(.72f,.68f,.57f),gold=new Color(.92f,.77f,.46f);
            _awBackdrop=AdminWindowTexture(new Color(0,0,0,.62f));
            _awPanel=AdminWindowTexture(new Color(.07f,.06f,.047f,.985f));
            _awCard=AdminWindowTexture(new Color(.125f,.111f,.088f,.99f));
            _awBorder=AdminWindowTexture(new Color(.50f,.40f,.25f,1));
            var button=AdminWindowTexture(new Color(.23f,.192f,.14f,1));var hover=AdminWindowTexture(new Color(.34f,.275f,.195f,1));
            var active=AdminWindowTexture(new Color(.46f,.34f,.17f,1));
            var blue=AdminWindowTexture(new Color(.16f,.31f,.46f,1));var blueHover=AdminWindowTexture(new Color(.22f,.42f,.61f,1));
            var red=AdminWindowTexture(new Color(.47f,.15f,.12f,1));var redHover=AdminWindowTexture(new Color(.60f,.24f,.18f,1));
            var field=AdminWindowTexture(new Color(.035f,.03f,.025f,1));
            GUIStyle Label(int size,Color text,bool bold=false)=>new GUIStyle(GUI.skin.label){fontSize=size,wordWrap=true,richText=false,
                fontStyle=bold?FontStyle.Bold:FontStyle.Normal,alignment=TextAnchor.UpperLeft,normal={textColor=text}};
            GUIStyle Button(Texture2D normal,Texture2D over,TextAnchor anchor=TextAnchor.MiddleCenter)
            {
                return new GUIStyle(GUI.skin.button){fontSize=17,richText=false,wordWrap=true,alignment=anchor,
                    padding=new RectOffset(12,12,7,7),normal={background=normal,textColor=ink},hover={background=over,textColor=Color.white},
                    active={background=over,textColor=Color.white},focused={background=over,textColor=Color.white}};
            }
            _awTitle=Label(27,ink,true);_awHeading=Label(19,gold,true);_awText=Label(17,ink);_awSmall=Label(15,muted);
            _awButton=Button(button,hover);_awSelected=Button(active,hover);_awPrimary=Button(blue,blueHover);_awDanger=Button(red,redHover);
            _awRecord=Button(button,hover,TextAnchor.MiddleLeft);
            _awField=new GUIStyle(GUI.skin.textField){fontSize=19,richText=false,padding=new RectOffset(10,10,7,7),
                normal={background=field,textColor=ink},focused={background=field,textColor=Color.white}};
        }
        private void DisposeAdminWindowStyles()
        {
            foreach(var t in _adminWindowTextures)if(t!=null)UnityEngine.Object.Destroy(t);
            _adminWindowTextures.Clear();_awTitle=_awText=_awSmall=_awHeading=_awButton=_awSelected=_awPrimary=_awDanger=_awRecord=_awField=null;
        }

        internal void DrawAdminWindow()
        {
            if(_adminWindowResetFocus)
            {
                _adminWindowResetFocus=false;GUIUtility.keyboardControl=0;GUIUtility.hotControl=0;
            }
            if(!_adminWindowOpen)return;
            Matrix4x4 oldMatrix=GUI.matrix;Color oldColor=GUI.color;bool oldEnabled=GUI.enabled;int oldDepth=GUI.depth;
            try
            {
                EnsureAdminWindowStyles();
                if(Event.current.type==EventType.Layout || _adminWindowDrawView==null)_adminWindowDrawView=_adminWindowView;
                var view=_adminWindowDrawView;
                var layout=AdminWindowLayout.Resolve(Screen.width,Screen.height);
                GUI.depth=-1100;GUI.color=Color.white;GUI.enabled=true;
                GUI.DrawTexture(new Rect(0,0,Screen.width,Screen.height),_awBackdrop);
                GUI.matrix=oldMatrix*Matrix4x4.TRS(new Vector3(layout.X,layout.Y,0),Quaternion.identity,new Vector3(layout.Scale,layout.Scale,1));
                float w=layout.LogicalWidth,h=layout.LogicalHeight;
                GUI.DrawTexture(new Rect(-1,-1,w+2,h+2),_awBorder);
                GUI.DrawTexture(new Rect(0,0,w,h),_awPanel);
                DrawAdminWindowContents(view,w,h,layout.Compact);
                // The native page is disabled and ordinary gameplay input held by the native menu;
                // consume leftover IMGUI input so an underlying HUD control cannot also act.
                if(Event.current.type!=EventType.Used && (Event.current.isMouse||Event.current.isKey))Event.current.Use();
            }
            catch(Exception e){Report(e);_adminWindowFault=true;}
            finally{GUI.matrix=oldMatrix;GUI.color=oldColor;GUI.enabled=oldEnabled;GUI.depth=oldDepth;}
        }

        private void DrawAdminWindowContents(AdminWindowView v,float w,float h,bool compact)
        {
            const float m=18,gap=8;
            GUI.Label(new Rect(m,10,w*.48f,38),"Administration",_awTitle);
            if(GUI.Button(new Rect(w-110,14,92,32),"Close",_awButton))_adminWindowCloseRequested=true;
            if(v==null){GUI.Label(new Rect(m,65,w-2*m,40),"Reading granted admin tools...",_awText);return;}
            GUI.Label(new Rect(m,47,w-2*m,30),v.Role+"   |   World "+v.World,_awSmall);
            var sections=v.Pages.Select(p=>p.Section).Distinct().OrderBy(s=>s).ToArray();
            var selected=v.Page?.Section??(sections.Length>0?sections[0]:AdminWindowSection.Players);
            int cols=compact?Math.Min(3,sections.Length):sections.Length;
            float top=80f;
            if(cols>0)
            {
                float tw=(w-2*m-gap*(cols-1))/cols;
                for(int i=0;i<sections.Length;i++)
                {
                    var section=sections[i];int row=i/cols,col=i%cols;
                    if(WindowButton(new Rect(m+col*(tw+gap),top+row*44,tw,38),AdminWindowLayout.SectionLabel(section),
                        section==selected?_awSelected:_awButton,!v.Typing))
                    {
                        var page=v.Pages.First(p=>p.Section==section);QueueAdminWindowCommand(v,()=>OpenAdminLeaf(page));
                    }
                }
                top+=((sections.Length+cols-1)/cols)*44f;
            }
            var pages=v.Pages.Where(p=>p.Section==selected).ToArray();
            int subCols=Math.Max(1,Math.Min(pages.Length,compact?3:6));
            if(pages.Length>1)
            {
                float bw=(w-2*m-gap*(subCols-1))/subCols;
                for(int i=0;i<pages.Length;i++)
                {
                    var page=pages[i];
                    if(WindowButton(new Rect(m+(i%subCols)*(bw+gap),top+(i/subCols)*42,bw,36),page.Label,
                        ReferenceEquals(page,v.Page)?_awSelected:_awButton,!v.Typing))
                        QueueAdminWindowCommand(v,()=>OpenAdminLeaf(page));
                }
                top+=((pages.Length+subCols-1)/subCols)*42f;
            }
            // Persistent footer: review page controls and explicit Apply never scroll offscreen.
            bool narrowPager=w<890f && v.PageCount>1 && v.Step!=null && !v.Typing;
            float foot=h-(narrowPager?112:64),bodyH=Math.Max(1,foot-top-8),bodyW=w-2*m;
            if(v.Typing)DrawAdminWindowText(v,new Rect(m,top,bodyW,bodyH));
            else if(!compact&&v.PlayerNavigation.Length!=0)
            {
                AdminWindowLayout.PlayerCardSplit(bodyW,bodyH,gap,out float leftW,out float detailH);
                float rightW=bodyW-leftW-gap;
                var left=new Rect(m,top,leftW,bodyH);var right=new Rect(m+leftW+gap,top,rightW,bodyH);
                _adminWindowLeftScroll=DrawAdminWindowEntries(v,left,"Players",_adminWindowLeftScroll,v.PlayerNavigation);
                _adminWindowCardScroll=DrawAdminWindowCaption(v,new Rect(right.x,right.y,right.width,detailH),"Selected player",_adminWindowCardScroll);
                _adminWindowRightScroll=DrawAdminWindowEntries(v,new Rect(right.x,right.y+detailH+gap,right.width,bodyH-detailH-gap),"Quick actions",_adminWindowRightScroll,null,true);
            }
            else
            {
                Rect left,right;
                if(compact){float split=(bodyH-gap)*.46f;left=new Rect(m,top,bodyW,split);right=new Rect(m,top+split+gap,bodyW,bodyH-split-gap);}
                else{float split=(bodyW-gap)*(v.HasRecords?.48f:.46f);left=new Rect(m,top,split,bodyH);right=new Rect(m+split+gap,top,bodyW-split-gap,bodyH);}
                if(v.HasRecords)
                {
                    _adminWindowLeftScroll=DrawAdminWindowEntries(v,left,"Results & filters",_adminWindowLeftScroll);
                    _adminWindowRightScroll=DrawAdminWindowCaption(v,right,"Details & status",_adminWindowRightScroll);
                }
                else
                {
                    _adminWindowLeftScroll=DrawAdminWindowCaption(v,left,v.Preview?"Review the proposed change":v.Heading+" - details",_adminWindowLeftScroll);
                    _adminWindowRightScroll=DrawAdminWindowEntries(v,right,"Actions",_adminWindowRightScroll);
                }
            }
            GUI.DrawTexture(new Rect(m,foot-6,w-2*m,1),_awBorder);
            if(WindowButton(new Rect(m,foot,142,40),"Back to Co-op",_awButton,true))QueueAdminWindowCommand(v,ReturnAdminWindowToCoop,true);
            if(WindowButton(new Rect(m+150,foot,100,40),"Back",_awButton,true))QueueAdminWindowCommand(v,BackAdminWindowContent,true);
            if(v.PageCount>1&&v.Step!=null&&!v.Typing)
            {
                float px=narrowPager?m:m+258,py=narrowPager?foot+54:foot;
                if(WindowButton(new Rect(px,py,66,40),"‹ Prev",_awButton,v.PageIndex>0))QueueAdminWindowCommand(v,()=>v.Step(-1));
                GUI.Label(new Rect(px+70,py+10,100,30),(v.PageIndex+1)+" / "+v.PageCount,_awSmall);
                if(WindowButton(new Rect(px+142,py,68,40),"Next ›",_awButton,v.PageIndex+1<v.PageCount))QueueAdminWindowCommand(v,()=>v.Step(1));
            }
            if(v.Primary.Label!=null&&!v.Typing)
            {
                float pw=Math.Min(330,w*.38f);var primary=v.Primary;
                if(WindowButton(new Rect(w-m-pw,foot,pw,50),primary.Label,v.Preview?_awDanger:_awPrimary,primary.Enabled))
                    QueueAdminWindowCommand(v,primary.Action);
            }
        }

        private bool WindowButton(Rect rect,string label,GUIStyle style,bool enabled)
        {
            bool old=GUI.enabled;Color color=GUI.color;
            try{GUI.enabled=old&&enabled;if(!enabled)GUI.color=new Color(color.r,color.g,color.b,.55f);return GUI.Button(rect,label??"",style);}
            finally{GUI.enabled=old;GUI.color=color;}
        }
        private Rect AdminPane(Rect rect,string title)
        {
            GUI.DrawTexture(rect,_awCard);GUI.Label(new Rect(rect.x+12,rect.y+10,rect.width-24,28),title,_awHeading);
            return new Rect(rect.x+10,rect.y+40,Math.Max(1,rect.width-20),Math.Max(1,rect.height-50));
        }
        private Vector2 DrawAdminWindowCaption(AdminWindowView v,Rect rect,string title,Vector2 scroll)
        {
            var content=AdminPane(rect,title);float textWidth=Math.Max(1,content.width-22);
            string text=string.IsNullOrEmpty(v.Caption)?"Choose a tool or record.":v.Caption;
            float height=Math.Max(content.height-1,_awText.CalcHeight(new GUIContent(text),Math.Max(1,textWidth-8))+24);
            scroll=GUI.BeginScrollView(content,scroll,new Rect(0,0,textWidth,height));
            try{GUI.Label(new Rect(4,4,textWidth-8,height-8),text,_awText);}
            finally{GUI.EndScrollView();}
            return scroll;
        }
        private Vector2 DrawAdminWindowEntries(AdminWindowView v,Rect rect,string title,Vector2 scroll,Entry[] entries=null,bool pairQuick=false)
        {
            var content=AdminPane(rect,title);float width=Math.Max(1,content.width-22);
            var shown=entries??v.Entries;
            bool pair=pairQuick&&width>=500f;
            void DrawEntry(Entry e,Rect cell)
            {
                string text=e.AdminRecord&&!string.IsNullOrEmpty(e.AdminSubtitle)?e.Label+"\n"+e.AdminSubtitle:e.Label;
                var style=e.AdminRecord?_awRecord:e.AdminGroup=="Quick help"?_awPrimary:
                    (e.AdminGroup=="Moderation"||e.AdminGroup=="Storage & ownership"?_awDanger:_awButton);
                if(WindowButton(cell,text,style,e.Enabled))
                {var action=e.Action;QueueAdminWindowCommand(v,()=>{if(e.AdminRecord)ResetAdminWindowScroll();action?.Invoke();});}
            }
            float Layout(bool paint)
            {
                float y=4;string group="";
                for(int i=0;i<shown.Length;i++)
                {
                    Entry e=shown[i];if(e.Label==null)continue;
                    if(!string.IsNullOrEmpty(e.AdminGroup)&&e.AdminGroup!=group)
                    {group=e.AdminGroup;if(paint)GUI.Label(new Rect(4,y,width-8,28),group,_awHeading);y+=32;}
                    bool two=pair&&e.AdminGroup=="Quick help"&&i+1<shown.Length&&shown[i+1].Label!=null&&shown[i+1].AdminGroup==e.AdminGroup;
                    if(two)
                    {
                        Entry second=shown[++i];float cellWidth=(width-14)*.5f;
                        float rowHeight=Math.Max(AdminEntryHeight(e,cellWidth+8),AdminEntryHeight(second,cellWidth+8));
                        if(paint){DrawEntry(e,new Rect(4,y,cellWidth,rowHeight));DrawEntry(second,new Rect(10+cellWidth,y,cellWidth,rowHeight));}
                        y+=rowHeight+6;
                    }
                    else
                    {
                        float rowHeight=AdminEntryHeight(e,width);
                        if(paint)DrawEntry(e,new Rect(4,y,width-8,rowHeight));
                        y+=rowHeight+6;
                    }
                }
                return y;
            }
            float height=Layout(false);
            scroll=GUI.BeginScrollView(content,scroll,new Rect(0,0,width,Math.Max(content.height-1,height)));
            try{Layout(true);}
            finally{GUI.EndScrollView();}
            return scroll;
        }
        private float AdminEntryHeight(Entry e,float width)
        {
            string text=e.AdminRecord&&!string.IsNullOrEmpty(e.AdminSubtitle)?e.Label+"\n"+e.AdminSubtitle:e.Label;
            return Math.Max(e.AdminRecord?56:38,(e.AdminRecord?_awRecord:_awButton).CalcHeight(new GUIContent(text),Math.Max(1,width-8))+4);
        }
        private void DrawAdminWindowText(AdminWindowView v,Rect rect)
        {
            var content=AdminPane(rect,"Enter value");string hint=(v.Caption??"").Split('\n')[0];
            GUI.Label(new Rect(content.x+12,content.y+8,content.width-24,50),hint,_awText);
            GUI.SetNextControlName("AdminWindowInput");
            _adminTypedText=CleanAdminInput(GUI.TextField(new Rect(content.x+12,content.y+64,content.width-24,42),_adminTypedText,_adminTypingLimit,_awField),_adminTypingLimit);
            if(_adminWindowFocusInput){GUI.FocusControl("AdminWindowInput");_adminWindowFocusInput=false;}
            bool enter=Event.current.type==EventType.KeyDown && (Event.current.keyCode==KeyCode.Return||Event.current.keyCode==KeyCode.KeypadEnter) &&
                GUI.GetNameOfFocusedControl()=="AdminWindowInput";
            bool submit=GUI.Button(new Rect(content.x+12,content.y+118,150,42),"Accept",_awPrimary);
            if(enter||submit){QueueAdminWindowCommand(v,()=>SubmitAdminWindowText(v),true);if(enter)Event.current.Use();}
            if(GUI.Button(new Rect(content.x+172,content.y+118,130,42),"Cancel",_awButton))
                QueueAdminWindowCommand(v,()=>{EndAdminTyping();_adminWindowDirty=true;},true);
        }
    }
}
