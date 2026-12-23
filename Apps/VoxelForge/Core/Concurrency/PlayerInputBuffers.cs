using System.Windows.Media.Media3D;

namespace VoxelForge.Native;

internal readonly record struct PlayerMotionSnapshot(int Revision, Point3D Eye, double Yaw, double Pitch);

internal sealed class PlayerMotionMailbox
{
    private readonly object _sync = new();
    private PlayerMotionSnapshot? _pending;
    private int _activeRevision;

    public void SetRevision(int revision, bool clearPending)
    {
        lock (_sync)
        {
            _activeRevision = revision;
            if (clearPending) _pending = null;
        }
    }

    public bool Publish(PlayerMotionSnapshot snapshot)
    {
        lock (_sync)
        {
            if (snapshot.Revision != _activeRevision) return false;
            _pending = snapshot;
            return true;
        }
    }

    public PlayerMotionSnapshot? TakeLatest()
    {
        lock (_sync)
        {
            PlayerMotionSnapshot? snapshot = _pending;
            _pending = null;
            return snapshot;
        }
    }

    public void Clear() => TakeLatest();
}
