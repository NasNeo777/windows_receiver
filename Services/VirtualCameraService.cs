using DirectN;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class VirtualCameraService : IDisposable
{
    private const string SourceClsid = "{570b1532-4fcb-472f-ae37-b5daf86abfd4}";
    private IComObject<IMFVirtualCamera>? _camera;
    private bool _mediaFoundationStarted;

    public void Start()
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
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_camera is not null)
        {
            _camera.Object.Remove();
            _camera.Dispose();
            _camera = null;
        }
        if (_mediaFoundationStarted)
        {
            MFFunctions.MFShutdown();
            _mediaFoundationStarted = false;
        }
    }
}
