namespace VoxelForge.Native;

internal enum TouchGestureKind { None, Look, Tap, LongPress, PanZoom, DragStart, DragMove, DragEnd }

/// <summary>DX/DY are pixels since the last event; Zoom is the finger distance ratio (above 1 = apart).</summary>
internal readonly record struct TouchGesture(TouchGestureKind Kind, double X = 0, double Y = 0,
    double DX = 0, double DY = 0, double Zoom = 1);

/// <summary>
/// One finger: drag looks, tap acts, holding still breaks. Two fingers: drag pans, pinch zooms.
/// A finger put down as "draggable" (on a selection handle, or drawing) drags the tool instead of looking.
/// Fed with raw contacts; knows nothing about windows.
/// </summary>
internal sealed class TouchGestures
{
    public const long LongPressMilliseconds = 500;
    private readonly record struct Contact(int Id, double X, double Y);
    private readonly List<Contact> _contacts = new(2);
    private double _startX, _startY;
    private long _startTime;
    private bool _moved;     // past the slop: it can no longer be a tap
    private bool _consumed;  // long press or second finger: nothing more until all fingers lift
    private bool _draggable;
    private bool _dragging;

    public double Slop { get; set; } = 14;
    public bool Active => _contacts.Count > 0;
    public bool AwaitingLongPress => _contacts.Count == 1 && !_moved && !_consumed;

    public TouchGesture Down(int id, double x, double y, long now, bool draggable = false)
    {
        _contacts.RemoveAll(contact => contact.Id == id);
        if (_contacts.Count >= 2) return default;
        _contacts.Add(new Contact(id, x, y));
        if (_contacts.Count == 1)
        {
            (_startX, _startY, _startTime) = (x, y, now);
            _moved = _consumed = _dragging = false;
            _draggable = draggable;
        }
        else
        {
            _consumed = true;
            return EndDrag();
        }
        return default;
    }

    public TouchGesture Move(int id, double x, double y, long now)
    {
        int index = _contacts.FindIndex(contact => contact.Id == id);
        if (index < 0) return default;
        Contact old = _contacts[index];
        _contacts[index] = new Contact(id, x, y);
        if (_contacts.Count == 2)
        {
            Contact other = _contacts[1 - index];
            double before = Math.Sqrt((old.X - other.X) * (old.X - other.X) + (old.Y - other.Y) * (old.Y - other.Y));
            double after = Math.Sqrt((x - other.X) * (x - other.X) + (y - other.Y) * (y - other.Y));
            double zoom = before > 1 && after > 1 ? after / before : 1;
            return new TouchGesture(TouchGestureKind.PanZoom, (x + other.X) / 2, (y + other.Y) / 2,
                (x - old.X) / 2, (y - old.Y) / 2, zoom);
        }
        if (_consumed) return default;
        if (!_moved)
        {
            if (Math.Abs(x - _startX) <= Slop && Math.Abs(y - _startY) <= Slop) return default;
            _moved = true;
            old = new Contact(id, _startX, _startY); // do not lose the movement inside the slop
            if (_draggable)
            {
                _dragging = true;
                return new TouchGesture(TouchGestureKind.DragStart, x, y, x - old.X, y - old.Y);
            }
        }
        return new TouchGesture(_dragging ? TouchGestureKind.DragMove : TouchGestureKind.Look,
            x, y, x - old.X, y - old.Y);
    }

    /// <summary>Call while a finger is down and still.</summary>
    public TouchGesture Tick(long now)
    {
        if (!AwaitingLongPress || now - _startTime < LongPressMilliseconds) return default;
        _consumed = true;
        return new TouchGesture(TouchGestureKind.LongPress, _startX, _startY);
    }

    public TouchGesture Up(int id, double x, double y, long now)
    {
        int index = _contacts.FindIndex(contact => contact.Id == id);
        if (index < 0) return default;
        _contacts.RemoveAt(index);
        if (_dragging)
        {
            _dragging = false;
            return new TouchGesture(TouchGestureKind.DragEnd, x, y);
        }
        if (_contacts.Count > 0 || _consumed || _moved) return default;
        return now - _startTime >= LongPressMilliseconds
            ? new TouchGesture(TouchGestureKind.LongPress, _startX, _startY)
            : new TouchGesture(TouchGestureKind.Tap, x, y);
    }

    /// <summary>A contact the system took away must not act.</summary>
    public TouchGesture Cancel(int id)
    {
        if (_contacts.RemoveAll(contact => contact.Id == id) == 0) return default;
        _consumed = true;
        return EndDrag();
    }

    /// <summary>Forget every finger: a release can get lost when another window takes over.</summary>
    public TouchGesture Reset()
    {
        _contacts.Clear();
        _consumed = true;
        return EndDrag();
    }

    private TouchGesture EndDrag()
    {
        if (!_dragging) return default;
        _dragging = false;
        return new TouchGesture(TouchGestureKind.DragEnd);
    }

    /// <summary>Which button a tap or long press stands for. Corners and ghosts always take a tap.</summary>
    public static bool Breaks(bool longPress, bool breakMode, bool placingCorners) =>
        longPress || (breakMode && !placingCorners);
}
