using SailwindCoop.Net;
namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        internal static bool IsVirtualCrewPayrollNegotiated()
        {lock(Sync)return Endpoints.TryGetNegotiated(VirtualCrewPayrollWire.Mod,out var e)&&(e.NegotiatedFlags&VirtualCrewPayrollWire.Flag)!=0;}
    }
}
