// SwDeviceCreate retains the module that supplies its callback. A delegate
// allocated by the CLR has no owning image, so forward through this DLL.
typedef void (__stdcall *DeviceCreated)(void *, long, void *, const unsigned short *);

static void __stdcall on_created(void *device, long result, void *context,
                                 const unsigned short *instance_id)
{
    DeviceCreated notify = (DeviceCreated)context;
    notify(device, result, 0, instance_id);
}

__declspec(dllexport) DeviceCreated __stdcall SillDeviceCallback(void)
{
    return on_created;
}
