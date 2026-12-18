using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class UiaFocus
{
    private static readonly Guid AutomationClass = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    private const int IsPasswordPropertyId = 30019;

    internal static bool IsPasswordFocused()
    {
        IUIAutomation? automation = null;
        IUIAutomationElement? element = null;
        try
        {
            var type = Type.GetTypeFromCLSID(AutomationClass);
            if (type is null)
                return false;
            automation = (IUIAutomation)Activator.CreateInstance(type)!;
            if (automation.GetFocusedElement(out element) != 0 || element is null)
                return false;
            if (element.GetCurrentPropertyValue(IsPasswordPropertyId, out var value) != 0)
                return false;
            return value is bool flag && flag;
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or
            MissingMethodException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            if (element is not null) Marshal.ReleaseComObject(element);
            if (automation is not null) Marshal.ReleaseComObject(automation);
        }
    }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        [PreserveSig] int CompareElements(IntPtr first, IntPtr second, out int same);
        [PreserveSig] int CompareRuntimeIds(IntPtr first, IntPtr second, out int same);
        [PreserveSig] int GetRootElement(out IUIAutomationElement root);
        [PreserveSig] int ElementFromHandle(IntPtr window, out IUIAutomationElement element);
        [PreserveSig] int ElementFromPoint(int x, int y, out IUIAutomationElement element);
        [PreserveSig] int GetFocusedElement(out IUIAutomationElement element);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        [PreserveSig] int SetFocus();
        [PreserveSig] int GetRuntimeId(IntPtr runtimeId);
        [PreserveSig] int FindFirst(int scope, IntPtr condition, out IntPtr found);
        [PreserveSig] int FindAll(int scope, IntPtr condition, out IntPtr found);
        [PreserveSig] int FindFirstBuildCache(int scope, IntPtr condition, IntPtr request, out IntPtr found);
        [PreserveSig] int FindAllBuildCache(int scope, IntPtr condition, IntPtr request, out IntPtr found);
        [PreserveSig] int BuildUpdatedCache(IntPtr request, out IntPtr updated);
        [PreserveSig] int GetCurrentPropertyValue(int propertyId,
            [MarshalAs(UnmanagedType.Struct)] out object value);
    }
}
