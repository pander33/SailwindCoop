using System;

namespace SailwindCoop.Runtime
{
    internal enum AdminWindowSection : byte { Players, Vessels, Objects, Observe, World, Tests }

    // Unity-free geometry policy so unusual resolutions can be exercised offline.
    internal readonly struct AdminWindowLayout
    {
        internal readonly float X,Y,Width,Height,Scale;
        internal readonly bool Compact;
        internal float LogicalWidth=>Width/Scale;
        internal float LogicalHeight=>Height/Scale;
        private AdminWindowLayout(float x,float y,float width,float height,float scale,bool compact)
        { X=x;Y=y;Width=width;Height=height;Scale=scale;Compact=compact; }
        internal static AdminWindowLayout Resolve(int screenWidth,int screenHeight)
        {
            float sw=Math.Max(1,screenWidth),sh=Math.Max(1,screenHeight);
            float preferred=Math.Max(.85f,Math.Min(1.75f,Math.Min(sw/1920f,sh/1080f)));
            float margin=Math.Min(16f,Math.Min(sw,sh)/10f);
            // Maintain enough logical height for stacked scroll panes on smaller resolutions.
            float scale=Math.Min(preferred,Math.Min((sw-2*margin)/800f,(sh-2*margin)/600f));
            float width=Math.Min(sw-2*margin,1560f*scale),height=Math.Min(sh-2*margin,860f*scale);
            return new AdminWindowLayout((sw-width)*.5f,(sh-height)*.5f,width,height,scale,width/scale<1060f || height/scale<620f);
        }
        internal static void PlayerCardSplit(float width,float height,float gap,out float rosterWidth,out float detailsHeight)
        {
            rosterWidth=Math.Max(1f,(width-gap)*.31f);
            detailsHeight=Math.Max(1f,Math.Min(205f,height*.37f));
        }
        internal static string SectionLabel(AdminWindowSection section)
        {
            switch(section)
            {
                case AdminWindowSection.Players:return "Players & access";
                case AdminWindowSection.Vessels:return "Vessels";
                case AdminWindowSection.Objects:return "Items & objects";
                case AdminWindowSection.Observe:return "Observe & flight";
                case AdminWindowSection.World:return "World";
                default:return "Testing";
            }
        }
    }
}
