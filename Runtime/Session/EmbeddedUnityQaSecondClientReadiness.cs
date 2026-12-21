#if EMBEDDED_OWNER_UNITY_QA
namespace SailwindCoop.Runtime
{
    internal enum EmbeddedQaSecondClientBlock : byte
    {
        NotPrivateOwnerStatus,
        OwnerNotPublished,
        UnexpectedPeerState,
        OwnerOnlyAdmission,
    }

    // Presentation only. This is not a permit, and publishing A's world
    // must not be interpreted as approval or a live admission path for B.
    internal static class EmbeddedQaSecondClientReadiness
    {
        internal static EmbeddedQaSecondClientBlock GetBlock(EmbeddedHostStatus status)
        {
            if (!status.LoopbackOnly) return EmbeddedQaSecondClientBlock.NotPrivateOwnerStatus;
            if (status.Stage != EmbeddedHostStage.Running) return EmbeddedQaSecondClientBlock.OwnerNotPublished;
            return status.Playing == 1 && status.Connected == 1
                ? EmbeddedQaSecondClientBlock.OwnerOnlyAdmission
                : EmbeddedQaSecondClientBlock.UnexpectedPeerState;
        }

        internal static string StatusNote(EmbeddedHostStatus status) => GetBlock(status) switch
        {
            EmbeddedQaSecondClientBlock.OwnerNotPublished => "\nSecond QA client: blocked. The owner world is not published.",
            EmbeddedQaSecondClientBlock.UnexpectedPeerState => "\nSecond QA client: blocked. Private peer counts do not match.",
            EmbeddedQaSecondClientBlock.OwnerOnlyAdmission => "\nSecond QA client: blocked. Only the owner can join this private world. A second peer needs a scoped ordinary admission lease.",
            _ => "",
        };
    }
}
#endif
