using DirectN;
using System.Collections.Concurrent;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class VirtualCameraService : IDisposable
{
    private const string SourceClsid = "{570b1532-4fcb-472f-ae37-b5daf86abfd4}";
    private IComObject<IMFVirtualCamera>? _camera;
    private bool _mediaFoundationStarted;
    private readonly BlockingCollection<Action> _operations = new();
    private readonly Thread _ownerThread;

    public VirtualCameraService()
    {
        _ownerThread = new Thread(() =>
        {
            foreach (var operation in _operations.GetConsumingEnumerable()) operation();
        }) { IsBackground = true, Name = "AntCamera Media Foundation" };
        _ownerThread.SetApartmentState(ApartmentState.MTA);
        _ownerThread.Start();
    }

    private void Invoke(Action operation)
    {
        if (Thread.CurrentThread == _ownerThread) { operation(); return; }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _operations.Add(() =>
        {
            try { operation(); completion.SetResult(); }
            catch (Exception error) { completion.SetException(error); }
        });
        completion.Task.GetAwaiter().GetResult();
    }

    public void Start() => Invoke(StartCore);

    /// <summary>
    /// Recreates an active virtual-camera session so Windows creates a fresh
    /// media source and reads the latest output size. Media Foundation keeps
    /// the media type of a running source, even after a client closes and
    /// reopens its capture handle.
    /// </summary>
    public bool RestartIfRunning()
    {
        var restarted = false;
        Invoke(() =>
        {
            if (_camera is null) return;
            StopCore();
            StartCore();
            restarted = true;
        });
        return restarted;
    }

    private void StartCore()
    {
        if (_camera is not null) return;
        try
        {
            MFFunctions.MFStartup();
            _mediaFoundationStarted = true;
            var result = Functions.MFCreateVirtualCamera(
                __MIDL___MIDL_itf_mfvirtualcamera_0000_0000_0001.MFVirtualCameraType_SoftwareCameraSource,
                __MIDL___MIDL_itf_mfvirtualcamera_0000_0000_0002.MFVirtualCameraLifetime_Session,
                __MIDL___MIDL_itf_mfvirtualcamera_0000_0000_0003.MFVirtualCameraAccess_CurrentUser,
                "Ant Mobile Camera",
                SourceClsid,
                null,
                0,
                out var camera);
            result.ThrowOnError();
            _camera = new ComObject<IMFVirtualCamera>(camera);
            _camera.Object.Start(null).ThrowOnError();
        }
        catch
        {
            StopCore();
            throw;
        }
    }

    public void Dispose() => Invoke(StopCore);

    private void StopCore()
    {
        if (_camera is not null)
        {
            var camera = _camera;
            _camera = null;
            try
            {
                camera.Object.Remove().ThrowOnError();
            }
            finally
            {
                try { camera.Object.Shutdown().ThrowOnError(); }
                finally { camera.Dispose(); }
            }
        }
        if (_mediaFoundationStarted)
        {
            MFFunctions.MFShutdown();
            _mediaFoundationStarted = false;
        }
    }
}
