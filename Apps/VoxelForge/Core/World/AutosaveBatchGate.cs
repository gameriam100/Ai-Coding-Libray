namespace VoxelForge.Native;

internal sealed class AutosaveBatchGate
{
    private int _batchDepth;
    private bool _saveRequested;

    public bool IsBatchActive => _batchDepth > 0;

    public void Begin()
    {
        checked { _batchDepth++; }
    }

    public bool RequestSave()
    {
        if (_batchDepth == 0)
            return true;

        _saveRequested = true;
        return false;
    }

    public bool End()
    {
        if (_batchDepth == 0)
            throw new InvalidOperationException("No autosave batch is active.");

        _batchDepth--;
        if (_batchDepth != 0 || !_saveRequested)
            return false;

        _saveRequested = false;
        return true;
    }
}
