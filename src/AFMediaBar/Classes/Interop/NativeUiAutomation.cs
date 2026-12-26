// 原生 COM UI Automation 客户端封装：替代旧版托管 System.Windows.Automation，
// 配合 AutomationElementMode.None 与显式 ReleaseComObject 防止 UIAutomationCore.dll 原生堆泄漏。
// Native COM UI Automation client wrapper replacing legacy managed System.Windows.Automation,
// using AutomationElementMode.None and explicit ReleaseComObject to prevent UIAutomationCore.dll native heap leaks.
using System.Runtime.InteropServices;

namespace AFMediaBar.Classes.Interop;

internal sealed class NativeUiAutomationSession : IDisposable
{
    private static readonly Guid CUIAutomationClassId = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");

    private const int TreeScopeElement = 1;
    private const int TreeScopeDescendants = 4;
    private const int AutomationElementModeNone = 0;

    private const int UiaBoundingRectanglePropertyId = 30001;
    private const int UiaProcessIdPropertyId = 30002;
    private const int UiaControlTypePropertyId = 30003;
    private const int UiaIsOffscreenPropertyId = 30022;

    internal const int ButtonControlTypeId = 50000;
    internal const int ListItemControlTypeId = 50007;
    internal const int MenuItemControlTypeId = 50011;
    internal const int SplitButtonControlTypeId = 50031;

    private IUIAutomation? _automation;
    private IUIAutomationCondition? _externalControlCondition;
    private IUIAutomationCacheRequest? _cacheRequest;
    private bool _disposed;

    internal readonly record struct CachedElement(bool IsOffscreen, int ControlTypeId, NativeMethods.RECT Bounds);

    internal bool TryQueryExternalTaskbarControls(IntPtr taskbarHandle, List<CachedElement> results)
    {
        if (_disposed || taskbarHandle == IntPtr.Zero)
            return false;

        if (!EnsureInitialized())
            return false;

        IUIAutomationElement? root = null;
        IUIAutomationElementArray? elements = null;
        try
        {
            var hr = _automation!.ElementFromHandle(taskbarHandle, out root);
            if (hr < 0 || root is null)
                return true;

            hr = root.FindAllBuildCache(TreeScopeDescendants, _externalControlCondition!, _cacheRequest!, out elements);
            if (hr < 0 || elements is null)
                return true;

            hr = elements.GetLength(out var length);
            if (hr < 0 || length <= 0)
                return true;

            for (var i = 0; i < length; i++)
            {
                IUIAutomationElement? element = null;
                try
                {
                    if (elements.GetElement(i, out element) < 0 || element is null)
                        continue;

                    if (element.GetCachedIsOffscreen(out var isOffscreen) < 0)
                        continue;
                    if (element.GetCachedControlType(out var controlType) < 0)
                        continue;
                    if (element.GetCachedBoundingRectangle(out var bounds) < 0)
                        continue;

                    results.Add(new CachedElement(isOffscreen != 0, controlType, bounds));
                }
                finally
                {
                    ReleaseCom(element);
                }
            }

            return true;
        }
        catch (COMException)
        {
            return true;
        }
        finally
        {
            ReleaseCom(elements);
            ReleaseCom(root);
        }
    }

    private bool EnsureInitialized()
    {
        if (_automation is not null && _externalControlCondition is not null && _cacheRequest is not null)
            return true;

        var temps = new List<object>();
        try
        {
            var type = Type.GetTypeFromCLSID(CUIAutomationClassId, throwOnError: true)!;
            var automation = (IUIAutomation?)Activator.CreateInstance(type);
            if (automation is null)
                return false;
            _automation = automation;

            Marshal.ThrowExceptionForHR(automation.CreatePropertyCondition(UiaControlTypePropertyId, NativeVariant.FromInt32(ButtonControlTypeId), out var buttonCond));
            temps.Add(buttonCond!);
            Marshal.ThrowExceptionForHR(automation.CreatePropertyCondition(UiaControlTypePropertyId, NativeVariant.FromInt32(SplitButtonControlTypeId), out var splitCond));
            temps.Add(splitCond!);
            Marshal.ThrowExceptionForHR(automation.CreatePropertyCondition(UiaControlTypePropertyId, NativeVariant.FromInt32(MenuItemControlTypeId), out var menuCond));
            temps.Add(menuCond!);
            Marshal.ThrowExceptionForHR(automation.CreatePropertyCondition(UiaControlTypePropertyId, NativeVariant.FromInt32(ListItemControlTypeId), out var listCond));
            temps.Add(listCond!);

            Marshal.ThrowExceptionForHR(automation.CreateOrCondition(buttonCond!, splitCond!, out var or1));
            temps.Add(or1!);
            Marshal.ThrowExceptionForHR(automation.CreateOrCondition(menuCond!, listCond!, out var or2));
            temps.Add(or2!);
            Marshal.ThrowExceptionForHR(automation.CreateOrCondition(or1!, or2!, out var interactiveCond));
            temps.Add(interactiveCond!);

            Marshal.ThrowExceptionForHR(automation.CreatePropertyCondition(UiaProcessIdPropertyId, NativeVariant.FromInt32(Environment.ProcessId), out var ownPidCond));
            temps.Add(ownPidCond!);
            Marshal.ThrowExceptionForHR(automation.CreateNotCondition(ownPidCond!, out var notOwnPidCond));
            temps.Add(notOwnPidCond!);
            Marshal.ThrowExceptionForHR(automation.CreateAndCondition(interactiveCond!, notOwnPidCond!, out var externalCond));
            _externalControlCondition = externalCond;

            Marshal.ThrowExceptionForHR(automation.CreateCacheRequest(out var cacheRequest));
            _cacheRequest = cacheRequest;
            Marshal.ThrowExceptionForHR(cacheRequest!.PutTreeScope(TreeScopeElement));
            Marshal.ThrowExceptionForHR(automation.GetControlViewCondition(out var controlViewCond));
            temps.Add(controlViewCond!);
            Marshal.ThrowExceptionForHR(cacheRequest.PutTreeFilter(controlViewCond!));
            // AutomationElementMode.None：只拷贝缓存属性，不保留远端/同进程 UIA Provider 的活跃 COM 引用。
            // AutomationElementMode.None: copy cached properties only without retaining live provider references.
            Marshal.ThrowExceptionForHR(cacheRequest.PutAutomationElementMode(AutomationElementModeNone));
            Marshal.ThrowExceptionForHR(cacheRequest.AddProperty(UiaIsOffscreenPropertyId));
            Marshal.ThrowExceptionForHR(cacheRequest.AddProperty(UiaBoundingRectanglePropertyId));
            Marshal.ThrowExceptionForHR(cacheRequest.AddProperty(UiaControlTypePropertyId));

            return true;
        }
        catch (Exception)
        {
            ReleaseSessionObjects();
            return false;
        }
        finally
        {
            for (var i = temps.Count - 1; i >= 0; i--)
                ReleaseCom(temps[i]);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ReleaseSessionObjects();
    }

    private void ReleaseSessionObjects()
    {
        ReleaseCom(_cacheRequest);
        _cacheRequest = null;
        ReleaseCom(_externalControlCondition);
        _externalControlCondition = null;
        ReleaseCom(_automation);
        _automation = null;
    }

    private static void ReleaseCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Data1;
        public nint Data2;

        public static NativeVariant FromInt32(int value) => new() { Vt = 3, Data1 = value };
    }

    // vtable 顺序来自 Windows UIAutomationCore.dll TypeLib，未使用槽位须保留。
    // Vtable order matches Windows UIAutomationCore.dll TypeLib; unused slots must remain.
    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void Slot03(); // CompareElements
        void Slot04(); // CompareRuntimeIds
        void Slot05(); // GetRootElement
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement? element); // 6
        void Slot07(); // ElementFromPoint
        void Slot08(); // GetFocusedElement
        void Slot09(); // GetRootElementBuildCache
        void Slot10(); // ElementFromHandleBuildCache
        void Slot11(); // ElementFromPointBuildCache
        void Slot12(); // GetFocusedElementBuildCache
        void Slot13(); // CreateTreeWalker
        void Slot14(); // ControlViewWalker
        void Slot15(); // ContentViewWalker
        void Slot16(); // RawViewWalker
        void Slot17(); // RawViewCondition
        [PreserveSig] int GetControlViewCondition(out IUIAutomationCondition? condition); // 18
        void Slot19(); // ContentViewCondition
        [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest? cacheRequest); // 20
        void Slot21(); // CreateTrueCondition
        void Slot22(); // CreateFalseCondition
        [PreserveSig] int CreatePropertyCondition(int propertyId, NativeVariant value, out IUIAutomationCondition? newCondition); // 23
        void Slot24(); // CreatePropertyConditionEx
        [PreserveSig] int CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition); // 25
        void Slot26(); // CreateAndConditionFromArray
        void Slot27(); // CreateAndConditionFromNativeArray
        [PreserveSig] int CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition); // 28
        void Slot29(); // CreateOrConditionFromArray
        void Slot30(); // CreateOrConditionFromNativeArray
        [PreserveSig] int CreateNotCondition(IUIAutomationCondition condition, out IUIAutomationCondition? newCondition); // 31
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition
    {
    }

    [ComImport, Guid("B32A92B5-BC25-4078-9C08-D7EE95C48E03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCacheRequest
    {
        [PreserveSig] int AddProperty(int propertyId); // 3
        [PreserveSig] int AddPattern(int patternId); // 4
        [PreserveSig] int Clone(out IUIAutomationCacheRequest? clonedRequest); // 5
        [PreserveSig] int GetTreeScope(out int scope); // 6
        [PreserveSig] int PutTreeScope(int scope); // 7
        [PreserveSig] int GetTreeFilter(out IUIAutomationCondition? filter); // 8
        [PreserveSig] int PutTreeFilter(IUIAutomationCondition filter); // 9
        [PreserveSig] int GetAutomationElementMode(out int mode); // 10
        [PreserveSig] int PutAutomationElementMode(int mode); // 11
    }

    [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        [PreserveSig] int GetLength(out int length); // 3
        [PreserveSig] int GetElement(int index, out IUIAutomationElement? element); // 4
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void Slot03(); // SetFocus
        void Slot04(); // GetRuntimeId
        void Slot05(); // FindFirst
        void Slot06(); // FindAll
        void Slot07(); // FindFirstBuildCache
        [PreserveSig] int FindAllBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElementArray? found); // 8
        void Slot09(); // BuildUpdatedCache
        void Slot10(); // GetCurrentPropertyValue
        void Slot11(); // GetCurrentPropertyValueEx
        void Slot12(); // GetCachedPropertyValue
        void Slot13(); // GetCachedPropertyValueEx
        void Slot14(); // GetCurrentPatternAs
        void Slot15(); // GetCachedPatternAs
        void Slot16(); // GetCurrentPattern
        void Slot17(); // GetCachedPattern
        void Slot18(); // GetCachedParent
        void Slot19(); // GetCachedChildren
        void Slot20(); // CurrentProcessId
        void Slot21(); // CurrentControlType
        void Slot22(); // CurrentLocalizedControlType
        void Slot23(); // CurrentName
        void Slot24(); // CurrentAcceleratorKey
        void Slot25(); // CurrentAccessKey
        void Slot26(); // CurrentHasKeyboardFocus
        void Slot27(); // CurrentIsKeyboardFocusable
        void Slot28(); // CurrentIsEnabled
        void Slot29(); // CurrentAutomationId
        void Slot30(); // CurrentClassName
        void Slot31(); // CurrentHelpText
        void Slot32(); // CurrentCulture
        void Slot33(); // CurrentIsControlElement
        void Slot34(); // CurrentIsContentElement
        void Slot35(); // CurrentIsPassword
        void Slot36(); // CurrentNativeWindowHandle
        void Slot37(); // CurrentItemType
        void Slot38(); // CurrentIsOffscreen
        void Slot39(); // CurrentOrientation
        void Slot40(); // CurrentFrameworkId
        void Slot41(); // CurrentIsRequiredForForm
        void Slot42(); // CurrentItemStatus
        void Slot43(); // CurrentBoundingRectangle
        void Slot44(); // CurrentLabeledBy
        void Slot45(); // CurrentAriaRole
        void Slot46(); // CurrentAriaProperties
        void Slot47(); // CurrentIsDataValidForForm
        void Slot48(); // CurrentControllerFor
        void Slot49(); // CurrentDescribedBy
        void Slot50(); // CurrentFlowsTo
        void Slot51(); // CurrentProviderDescription
        void Slot52(); // CachedProcessId
        [PreserveSig] int GetCachedControlType(out int retVal); // 53
        void Slot54(); // CachedLocalizedControlType
        void Slot55(); // CachedName
        void Slot56(); // CachedAcceleratorKey
        void Slot57(); // CachedAccessKey
        void Slot58(); // CachedHasKeyboardFocus
        void Slot59(); // CachedIsKeyboardFocusable
        void Slot60(); // CachedIsEnabled
        void Slot61(); // CachedAutomationId
        void Slot62(); // CachedClassName
        void Slot63(); // CachedHelpText
        void Slot64(); // CachedCulture
        void Slot65(); // CachedIsControlElement
        void Slot66(); // CachedIsContentElement
        void Slot67(); // CachedIsPassword
        void Slot68(); // CachedNativeWindowHandle
        void Slot69(); // CachedItemType
        [PreserveSig] int GetCachedIsOffscreen(out int retVal); // 70
        void Slot71(); // CachedOrientation
        void Slot72(); // CachedFrameworkId
        void Slot73(); // CachedIsRequiredForForm
        void Slot74(); // CachedItemStatus
        [PreserveSig] int GetCachedBoundingRectangle(out NativeMethods.RECT retVal); // 75
    }
}
