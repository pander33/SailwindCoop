using System;

namespace SailwindCoop.Net
{
    // Pure scope and freshness contract, shared by wire, UI and offline receipt tests.
    internal readonly struct AdminWeatherScope : IEquatable<AdminWeatherScope>
    {
        internal const string VerifiedStorm="env.storm.verified",WindSeed="env.wind.seed";
        internal const int FreshMs=15000;
        internal static bool IsNativeAction(string action)=>action==VerifiedStorm || action==WindSeed;
        internal readonly uint Bubble,Epoch,Leader;
        internal AdminWeatherScope(uint bubble,uint epoch,uint leader)
        { Bubble=bubble; Epoch=epoch; Leader=leader; }
        internal bool Valid=>Bubble!=0 && Epoch!=0 && Leader!=0;
        public bool Equals(AdminWeatherScope other)=>Bubble==other.Bubble && Epoch==other.Epoch && Leader==other.Leader;
        public override bool Equals(object obj)=>obj is AdminWeatherScope other && Equals(other);
        public override int GetHashCode()=>unchecked((int)(Bubble*397u^Epoch*31u^Leader));

        // Use the query send time, not response arrival; this conservatively
        // includes all network delay in the displayed age. No sample is fresh
        // if the local monotonic cut cannot be established.
        internal static bool Fresh(int ageMs,double queryAt,double now)
        {
            if(ageMs<0 || double.IsNaN(now) || double.IsInfinity(now) ||
                double.IsNaN(queryAt) || double.IsInfinity(queryAt) ||
                queryAt<0 || now<queryAt)return false;
            return ageMs/1000d+now-queryAt<=FreshMs/1000d;
        }
    }
}