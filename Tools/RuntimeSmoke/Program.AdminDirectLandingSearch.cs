using SailwindCoop.Runtime;


internal static partial class Program
{
    private static void TestAdminDirectLandingSearch()
    {
        var p=new AdminDirectLandingSearch(10f);
        Assert(p.TryNext(10f,out var east,out var north)&&east==2f&&north==0f,"first bounded offset");
        Assert(p.Check(10.01f,true,false,5,0)==AdminDirectLandingSearch.Decision.Wait,"await candidate-specific water result");
        Assert(p.Check(10.02f,true,true,5,5)==AdminDirectLandingSearch.Decision.Next,"wet first landing rejected, continue");
        Assert(p.TryNext(10.02f,out var west,out north)&&west==-2f&&north==0f,"second independent offset");
        Assert(p.Check(10.04f,true,true,5,0)==AdminDirectLandingSearch.Decision.Land,"dry second landing selected");
        var timeout=new AdminDirectLandingSearch(20f);
        Assert(timeout.TryNext(20f,out _,out _)&&timeout.Check(20.36f,true,false,0,0)==AdminDirectLandingSearch.Decision.Next,"cold sample cannot starve search");
        Assert(timeout.TryNext(20.36f,out _,out _)&&timeout.Check(20.37f,false,true,5,0)==AdminDirectLandingSearch.Decision.Next,"geometry/occupancy changed, continue");
        int count=2;while(timeout.TryNext(20.4f,out _,out _))count++;
        Assert(count==8&&!timeout.TryNext(20.5f,out _,out _),"exact eight bounded offsets, no retries");
        Assert(!new AdminDirectLandingSearch(30f).TryNext(33f,out _,out _),"overall deadline");
    }
}
