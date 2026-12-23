using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

internal readonly record struct PlayerMotionSnapshot(int Revision, Point3D Eye, double Yaw, double Pitch, long PoseSequence, long InputSequence);

internal sealed class PlayerMotionMailbox
{
    private readonly RevisionedLatestMailbox<PlayerMotionSnapshot> _mailbox = new();

    public void SetRevision(int revision, bool clearPending) =>
        _mailbox.SetRevision(revision, clearPending);

    public bool Publish(PlayerMotionSnapshot snapshot) =>
        _mailbox.Publish(snapshot.Revision, snapshot);

    public PlayerMotionSnapshot? TakeLatest() =>
        _mailbox.TakeLatest()?.Value;

    public void Clear() => _mailbox.Clear();
}
