using System;
// Geometry is applied by the native caller; the scan is deterministic.

namespace SailwindCoop.Runtime
{
    // Bounded one-shot native dry-shore search. Candidate-specific polling
    // windows prevent an unavailable or wet sample starving the other offsets.
    internal sealed class AdminDirectLandingSearch
    {
        internal enum Decision { Wait, Next, Land }
        private static readonly float[] X={2f,-2f,0f,0f,1.6f,-1.6f,1.6f,-1.6f};
        private static readonly float[] Z={0f,0f,2f,-2f,1.6f,1.6f,-1.6f,-1.6f};
        private readonly float _until;
        private int _next;
        private float _sampleUntil;
        internal AdminDirectLandingSearch(float now){_until=now+3f;}
        internal bool TryNext(float now,out float x,out float z)
        {
            x=z=0;if(now>=_until||_next>=X.Length)return false;
            x=X[_next];z=Z[_next++];_sampleUntil=Math.Min(_until,now+.35f);return true;
        }
        internal Decision Check(float now,bool geometry,bool gotWater,float floorY,float waterY)
        {
            if(!geometry||now>=_until||now>=_sampleUntil)return Decision.Next;
            if(!gotWater)return Decision.Wait;
            return !float.IsNaN(waterY)&&!float.IsInfinity(waterY)&&!float.IsNaN(floorY)&&!float.IsInfinity(floorY)&&
                floorY>waterY+.5f?Decision.Land:Decision.Next;
        }
    }
}
