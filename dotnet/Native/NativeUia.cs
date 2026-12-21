using System;
using System.Runtime.InteropServices;

namespace TaskbarVolumeControl.Native
{
    internal static class UiaConstants
    {
        public const int UIA_RuntimeIdPropertyId = 30000;
        public const int UIA_BoundingRectanglePropertyId = 30001;
        public const int UIA_ControlTypePropertyId = 30003;
        public const int UIA_NamePropertyId = 30005;
        public const int UIA_AutomationIdPropertyId = 30011;
        public const int UIA_ClassNamePropertyId = 30012;
        public const int UIA_LegacyIAccessibleNamePropertyId = 30092;

        public const int UIA_ButtonControlTypeId = 50000;
        public const int UIA_ListItemControlTypeId = 50007;
        public const int UIA_MenuItemControlTypeId = 50011;
    }

    internal enum TreeScope
    {
        None = 0,
        Element = 1,
        Children = 2,
        Descendants = 4,
        Parent = 8,
        Ancestors = 16,
        Subtree = Element | Children | Descendants
    }

    internal enum AutomationElementMode
    {
        None = 0,
        Full = 1
    }

    [ComImport]
    [Guid("E22AD333-B25F-460C-83D0-0581107395C9")]
    internal class CUIAutomation8Class
    {
    }

    [ComImport]
    [Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomation
    {
        [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
        [PreserveSig] int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, out int areSame);
        [PreserveSig] int GetRootElement(out IUIAutomationElement? root);
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement? element);
        [PreserveSig] int ElementFromPoint(Win32Native.POINT pt, out IUIAutomationElement? element);
        [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
        [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? root);
        [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
        [PreserveSig] int ElementFromPointBuildCache(Win32Native.POINT pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
        [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
        [PreserveSig] int CreateTreeWalker(IntPtr pCondition, out IUIAutomationTreeWalker? walker);
        [PreserveSig] int get_ControlViewWalker(out IUIAutomationTreeWalker? walker);
        [PreserveSig] int get_ContentViewWalker(out IUIAutomationTreeWalker? walker);
        [PreserveSig] int get_RawViewWalker(out IUIAutomationTreeWalker? walker);
        [PreserveSig] int get_RawViewCondition(out IntPtr condition);
        [PreserveSig] int get_ControlViewCondition(out IntPtr condition);
        [PreserveSig] int get_ContentViewCondition(out IntPtr condition);
        [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest? cacheRequest);
    }

    [ComImport]
    [Guid("34723AFF-0C9D-49D0-9896-7AB52DF8CD8A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomation2
    {
        // Inherited IUIAutomation vtable slots 3..60
        [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
        [PreserveSig] int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, out int areSame);
        [PreserveSig] int GetRootElement(out IUIAutomationElement? root);
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement? element);
        [PreserveSig] int ElementFromPoint(Win32Native.POINT pt, out IUIAutomationElement? element);
        [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
        [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? root);
        [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
        [PreserveSig] int ElementFromPointBuildCache(Win32Native.POINT pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
        [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
        [PreserveSig] int CreateTreeWalker(IntPtr pCondition, out IUIAutomationTreeWalker? walker);
        [PreserveSig] int get_ControlViewWalker(out IUIAutomationTreeWalker? walker);
        [PreserveSig] int get_ContentViewWalker(out IUIAutomationTreeWalker? walker);
        [PreserveSig] int get_RawViewWalker(out IUIAutomationTreeWalker? walker);
        [PreserveSig] int get_RawViewCondition(out IntPtr condition);
        [PreserveSig] int get_ControlViewCondition(out IntPtr condition);
        [PreserveSig] int get_ContentViewCondition(out IntPtr condition);
        [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest? cacheRequest);
        [PreserveSig] int CreateTrueCondition(out IntPtr newCondition);
        [PreserveSig] int CreateFalseCondition(out IntPtr newCondition);
        [PreserveSig] int CreatePropertyCondition(int propertyId, object value, out IntPtr newCondition);
        [PreserveSig] int CreatePropertyConditionEx(int propertyId, object value, int flags, out IntPtr newCondition);
        [PreserveSig] int CreateAndCondition(IntPtr condition1, IntPtr condition2, out IntPtr newCondition);
        [PreserveSig] int CreateAndConditionFromArray(IntPtr conditions, out IntPtr newCondition);
        [PreserveSig] int CreateAndConditionFromNativeArray(IntPtr conditions, int conditionCount, out IntPtr newCondition);
        [PreserveSig] int CreateOrCondition(IntPtr condition1, IntPtr condition2, out IntPtr newCondition);
        [PreserveSig] int CreateOrConditionFromArray(IntPtr conditions, out IntPtr newCondition);
        [PreserveSig] int CreateOrConditionFromNativeArray(IntPtr conditions, int conditionCount, out IntPtr newCondition);
        [PreserveSig] int CreateNotCondition(IntPtr condition, out IntPtr newCondition);
        [PreserveSig] int AddAutomationEventHandler(int eventId, IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveAutomationEventHandler(int eventId, IUIAutomationElement element, IntPtr handler);
        [PreserveSig] int AddPropertyChangedEventHandlerNativeArray(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, IntPtr handler, IntPtr propertyArray, int propertyCount);
        [PreserveSig] int AddPropertyChangedEventHandler(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, IntPtr handler, IntPtr propertyArray);
        [PreserveSig] int RemovePropertyChangedEventHandler(IUIAutomationElement element, IntPtr handler);
        [PreserveSig] int AddStructureChangedEventHandler(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveStructureChangedEventHandler(IUIAutomationElement element, IntPtr handler);
        [PreserveSig] int AddFocusChangedEventHandler(IUIAutomationCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveFocusChangedEventHandler(IntPtr handler);
        [PreserveSig] int RemoveAllEventHandlers();
        [PreserveSig] int IntNativeArrayToSafeArray(IntPtr array, int arrayCount, out IntPtr safeArray);
        [PreserveSig] int IntSafeArrayToNativeArray(IntPtr intArray, out IntPtr array, out int arrayCount);
        [PreserveSig] int RectToVariant(Win32Native.RECT rc, out object var);
        [PreserveSig] int VariantToRect(object var, out Win32Native.RECT rc);
        [PreserveSig] int SafeArrayToRectNativeArray(IntPtr rects, out IntPtr rectArray, out int rectArrayCount);
        [PreserveSig] int CreateProxyFactoryEntry(IntPtr factory, out IntPtr factoryEntry);
        [PreserveSig] int get_ProxyFactoryMapping(out IntPtr factoryMapping);
        [PreserveSig] int GetPropertyProgrammaticName(int property, [MarshalAs(UnmanagedType.BStr)] out string? name);
        [PreserveSig] int GetPatternProgrammaticName(int pattern, [MarshalAs(UnmanagedType.BStr)] out string? name);
        [PreserveSig] int PollForPotentialSupportedPatterns(IUIAutomationElement pElement, out IntPtr patternIds, out IntPtr patternNames);
        [PreserveSig] int PollForPotentialSupportedProperties(IUIAutomationElement pElement, out IntPtr propertyIds, out IntPtr propertyNames);
        [PreserveSig] int CheckNotSupported(object value, out int isNotSupported);
        [PreserveSig] int get_ReservedNotSupportedValue(out object? notSupportedValue);
        [PreserveSig] int get_ReservedMixedAttributeValue(out object? mixedAttributeValue);
        [PreserveSig] int ElementFromIAccessible(IntPtr accessible, int childId, out IUIAutomationElement? element);
        [PreserveSig] int ElementFromIAccessibleBuildCache(IntPtr accessible, int childId, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);

        // IUIAutomation2 additions (slots 61..66)
        [PreserveSig] int get_AutoSetFocus(out int autoSetFocus);
        [PreserveSig] int put_AutoSetFocus(int autoSetFocus);
        [PreserveSig] int get_ConnectionTimeout(out uint timeout);
        [PreserveSig] int put_ConnectionTimeout(uint timeout);
        [PreserveSig] int get_TransactionTimeout(out uint timeout);
        [PreserveSig] int put_TransactionTimeout(uint timeout);
    }

    [ComImport]
    [Guid("B32A92B5-BC25-4078-9C08-D7EE95C48E03")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationCacheRequest
    {
        [PreserveSig] int AddProperty(int propertyId);
        [PreserveSig] int AddPattern(int patternId);
        [PreserveSig] int Clone(out IUIAutomationCacheRequest? clonedRequest);
        [PreserveSig] int get_TreeScope(out TreeScope scope);
        [PreserveSig] int put_TreeScope(TreeScope scope);
        [PreserveSig] int get_TreeFilter(out IntPtr filter);
        [PreserveSig] int put_TreeFilter(IntPtr filter);
        [PreserveSig] int get_AutomationElementMode(out AutomationElementMode mode);
        [PreserveSig] int put_AutomationElementMode(AutomationElementMode mode);
    }

    [ComImport]
    [Guid("4042C624-389C-4AFC-A630-9DF854A541FC")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationTreeWalker
    {
        [PreserveSig] int GetParentElement(IUIAutomationElement element, out IUIAutomationElement? parent);
        [PreserveSig] int GetFirstChildElement(IUIAutomationElement element, out IUIAutomationElement? first);
        [PreserveSig] int GetLastChildElement(IUIAutomationElement element, out IUIAutomationElement? last);
        [PreserveSig] int GetNextSiblingElement(IUIAutomationElement element, out IUIAutomationElement? next);
        [PreserveSig] int GetPreviousSiblingElement(IUIAutomationElement element, out IUIAutomationElement? previous);
        [PreserveSig] int NormalizeElement(IUIAutomationElement element, out IUIAutomationElement? normalized);
        [PreserveSig] int GetParentElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? parent);
        [PreserveSig] int GetFirstChildElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? first);
    }

    [ComImport]
    [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElement
    {
        [PreserveSig] int SetFocus();
        [PreserveSig] int GetRuntimeId(out IntPtr runtimeId);
        [PreserveSig] int FindFirst(TreeScope scope, IntPtr condition, out IUIAutomationElement? found);
        [PreserveSig] int FindAll(TreeScope scope, IntPtr condition, out IntPtr found);
        [PreserveSig] int FindFirstBuildCache(TreeScope scope, IntPtr condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? found);
        [PreserveSig] int FindAllBuildCache(TreeScope scope, IntPtr condition, IUIAutomationCacheRequest cacheRequest, out IntPtr found);
        [PreserveSig] int BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? updatedElement);
        [PreserveSig] int GetCurrentPropertyValue(int propertyId, out object? retVal);
        [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, out object? retVal);
        [PreserveSig] int GetCachedPropertyValue(int propertyId, out object? retVal);
        [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, out object? retVal);
    }
}
