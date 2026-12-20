using System;

namespace SailwindCoop.Net
{
    [Flags]
    internal enum NativeDomainContract : byte
    {
        None = 0, Meals = 1, Water = 2, Charts = 4, Freight = 8, All = Meals | Water | Charts | Freight
    }
}
