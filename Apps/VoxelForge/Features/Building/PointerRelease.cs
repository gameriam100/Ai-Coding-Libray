using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void WorldView_MouseUp(object sender, MouseButtonEventArgs e)
    {
        bool preservePinnedMenu = BuildViewModeRules.ShouldPreservePinnedSpectateMenu(
            _isPinned, _buildViewMode, GuiPanel.Visibility == Visibility.Visible);
        try
        {
            if (!IsFirstPersonPointerSourceActive(PointerButtonInputSource.Wpf))
            {
                e.Handled = true;
                return;
            }
            WorldView_MouseUpCore(e.ChangedButton, e.GetPosition(OpenGlViewport), nativeInput: false,
                inputSource: PointerButtonInputSource.Wpf);
            RestoreInteractivePointerLockAfterButtonInput();
            e.Handled = true;
        }
        finally
        {
            RestorePinnedSpectateMenuAfterViewportInput(preservePinnedMenu);
        }
    }

    private void WorldView_MouseUpCore(MouseButton changedButton, Point viewportPoint, bool nativeInput,
        PointerButtonInputSource inputSource = PointerButtonInputSource.Wpf)
    {
        if (!_editorStateInitialized) return;
        if (!TryAcceptPointerButtonTransition(changedButton, pressed: false, inputSource)) return;
        if (_isInteractive && !_interactiveMenuOpen)
            ApplyPendingLookBeforePointerAction();
        if (changedButton is MouseButton.Left or MouseButton.Right)
            RecordFirstPersonBuildActionPose();

        if (Demo7EngineMode.Active)
        {
            if (changedButton == MouseButton.Middle)
            {
                _isOrbiting = false;
                FlushOrbitCameraUpdate();
                if (!nativeInput && Mouse.Captured == OpenGlViewport)
                    Mouse.Capture(null);
            }
            return;
        }

        if ((changedButton == MouseButton.Left && !_leftDragging && _rightDragging) ||
            (changedButton == MouseButton.Right && !_rightDragging && _leftDragging))
            return;

        if (changedButton == MouseButton.Right && _rightDragging)
        {
            Point finalPoint = _isInteractive && !_interactiveMenuOpen
                ? RendererViewportCenter
                : ToRendererViewportPoint(viewportPoint);
            HandlePlaceMovement(finalPoint);
        }
        if (changedButton == MouseButton.Left && _selectionDrag is not null)
        {
            EndSelectionHandleDrag();
            EndPointerAutosaveBatch();
            if (!nativeInput && (!_isInteractive || _interactiveMenuOpen) && Mouse.Captured == OpenGlViewport)
                Mouse.Capture(null);
            return;
        }
        if (changedButton == MouseButton.Middle)
        {
            _isOrbiting = false;
            FlushOrbitCameraUpdate();
        }
        if (changedButton == MouseButton.Left)
        {
            _leftDragging = false;
            _lastSmallBreakCell = null;
            CommitActiveVoxelStroke();
        }
        if (changedButton == MouseButton.Right)
        {
            _rightDragging = false;
            _lastSmallPlaceCell = null;
            if (_smallBlocksMode || _smallPlaceStrokeCells.Count > 0) CommitSmallPlaceStroke();
            else CommitActiveVoxelStroke();
        }
        if (!nativeInput && (!_isInteractive || _interactiveMenuOpen) &&
            !_isOrbiting && !_rightDragging && !_leftDragging &&
            Mouse.Captured == OpenGlViewport)
            Mouse.Capture(null);
        if (!_rightDragging && !_leftDragging)
        {
            if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
            {
                _strokeUndoCaptured = false;
                _drawingAxis = null;
                _editTimer.Stop();
            }
            else
            {
                _lastEditTick = DateTime.UtcNow;
                _editTimer.Start();
            }
            ScheduleAutosave();
            if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
                EndPointerAutosaveBatch();
        }
        
    
    }

    private void WorldView_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_editorStateInitialized) return;
        FinalizePointerInteractions();
    }

    private void FinalizePointerInteractions(bool preserveDrawingAxis = false)
    {
        if (_selectionDrag is not null)
            EndSelectionHandleDrag();

        if (_rightDragging)
        {
            Point finalPoint = _isInteractive && !_interactiveMenuOpen
                ? RendererViewportCenter
                : _lastPreviewPoint;
            HandlePlaceMovement(finalPoint);
            _rightDragging = false;
            _lastSmallPlaceCell = null;
            if (_smallBlocksMode || _smallPlaceStrokeCells.Count > 0)
                CommitSmallPlaceStroke();
            else
                CommitActiveVoxelStroke();
        }

        if (_leftDragging)
        {
            _leftDragging = false;
            _lastSmallBreakCell = null;
            CommitActiveVoxelStroke();
        }

        if (_smallPlaceStrokeCells.Count > 0)
            CommitSmallPlaceStroke();

        if (_isOrbiting)
        {
            _isOrbiting = false;
            FlushOrbitCameraUpdate();
        }

        if (_placeQueue.Count == 0 && _breakQueue.Count == 0)
        {
            _strokeUndoCaptured = false;
            if (!preserveDrawingAxis) _drawingAxis = null;
            _editTimer.Stop();
            EndPointerAutosaveBatch();
        }
        else
        {
            _lastEditTick = DateTime.UtcNow;
            _editTimer.Start();
        }

        // A deliberate menu-close capture release must preserve the down transition
        // that is currently being handled. All other capture/focus losses invalidate it.
        if (!_preservePointerButtonStateOnCaptureLoss)
            _pointerButtonEventGate.Reset();
    }

    private const int VkLeftButton = 0x01;
    private const int VkRightButton = 0x02;
    private const int VkMiddleButton = 0x04;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private void RecoverMissedFirstPersonPointerReleases()
    {
        if (!_isInteractive || _interactiveMenuOpen || !IsActive) return;

        int physicalMask = 0;
        if ((GetAsyncKeyState(VkLeftButton) & 0x8000) != 0) physicalMask |= 1;
        if ((GetAsyncKeyState(VkRightButton) & 0x8000) != 0) physicalMask |= 2;
        if ((GetAsyncKeyState(VkMiddleButton) & 0x8000) != 0) physicalMask |= 4;

        Volatile.Write(ref _lastPhysicalPointerPressedMask, physicalMask);
        int missingMask = _pointerButtonEventGate.GetMissingReleaseMask(physicalMask);
        Volatile.Write(ref _lastMissingPointerReleaseMask, missingMask);
        if (missingMask == 0) return;
        Interlocked.Exchange(ref _lastPointerRecoveryTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());

        Point center = RendererViewportCenter;
        if ((missingMask & 1) != 0)
        {
            _renderHost.ReconcilePointerButtonReleased(RenderPointerButton.Left);
            WorldView_MouseUpCore(MouseButton.Left, center, nativeInput: true,
                inputSource: PointerButtonInputSource.PhysicalRecovery);
        }
        if ((missingMask & 2) != 0)
        {
            _renderHost.ReconcilePointerButtonReleased(RenderPointerButton.Right);
            WorldView_MouseUpCore(MouseButton.Right, center, nativeInput: true,
                inputSource: PointerButtonInputSource.PhysicalRecovery);
        }
        if ((missingMask & 4) != 0)
        {
            _renderHost.ReconcilePointerButtonReleased(RenderPointerButton.Middle);
            WorldView_MouseUpCore(MouseButton.Middle, center, nativeInput: true,
                inputSource: PointerButtonInputSource.PhysicalRecovery);
        }
    }

    private void WorldView_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        WorldView_MouseWheelCore(e.Delta);
        e.Handled = true;
    }

    private void WorldView_MouseWheelCore(double delta)
    {
        if (!_editorStateInitialized || delta == 0) return;
        if (_isInteractive)
        {
            AdjustMovementSpeedFromWheel(delta);
            return;
        }
        if (_interactiveMenuOpen) return;
        _distance = Math.Clamp(_distance * (delta > 0 ? 0.88 : 1.14), 3.5, 500);
        ScheduleOrbitCameraUpdate();
    }

    private void WorldView_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isInteractive && !_rightDragging && !_leftDragging)
        {
            _lastPreviewSignature = null;
            ClearPreviewGeometry();
        }
    }

}
