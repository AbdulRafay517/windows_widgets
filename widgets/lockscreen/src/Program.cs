using System.Runtime.InteropServices;
using LockWidgets;

if (args is ["--preview", var dir])
{
    await Preview.Run(dir);
    return;
}

WinRT.ComWrappersSupport.InitializeComWrappers();
var factory = new WidgetProviderFactory<Provider>();
Marshal.ThrowExceptionForHR(Native.CoRegisterClassObject(Provider.Clsid, factory, 0x4 /*LOCAL_SERVER*/, 0x1 /*MULTIPLEUSE*/, out uint cookie));
Provider.Exit.WaitOne();
Native.CoRevokeClassObject(cookie);
GC.KeepAlive(factory);
