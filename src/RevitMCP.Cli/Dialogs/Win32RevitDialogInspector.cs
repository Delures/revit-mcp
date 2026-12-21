using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace RevitMCP.Cli.Dialogs
{
    /// <summary>
    /// Out-of-process Windows dialog inspector and interactor for Revit modal/popup dialogs.
    /// Runs inside RevitMCP.Cli using Win32 API + native COM UI Automation (UIAutomationCore.dll)
    /// so it works even when Revit's UI thread is blocked by a modal dialog and ExternalEvent cannot fire.
    /// </summary>
    public sealed class Win32RevitDialogInspector : IRevitDialogInspector
    {
        private const uint GW_OWNER = 4;
        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint BM_CLICK = 0x00F5;
        private const uint WM_CLOSE = 0x0010;
        private const int UIA_ButtonControlTypeId = 50000;
        private const int UIA_TextControlTypeId = 50020;
        private const int UIA_InvokePatternId = 10000;

        public IReadOnlyList<RevitDialogInfo> ListDialogs(int processId, long mainWindowHandle = 0)
        {
            var results = new List<RevitDialogInfo>();
            if (processId <= 0 || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return results;
            }

            IntPtr mainHwnd = new IntPtr(mainWindowHandle);
            bool mainDisabled = mainHwnd != IntPtr.Zero && IsWindow(mainHwnd) && !IsWindowEnabled(mainHwnd);

            var candidateHandles = new List<IntPtr>();
            var seen = new HashSet<IntPtr>();

            // 1. Prioritize GetLastActivePopup(mainHwnd) when available — this is almost always the active modal dialog.
            if (mainHwnd != IntPtr.Zero && IsWindow(mainHwnd))
            {
                IntPtr lastPopup = GetLastActivePopup(mainHwnd);
                if (lastPopup != IntPtr.Zero &&
                    lastPopup != mainHwnd &&
                    IsWindowVisible(lastPopup) &&
                    GetWindowPid(lastPopup) == processId &&
                    seen.Add(lastPopup))
                {
                    candidateHandles.Add(lastPopup);
                }
            }

            // 2. Enumerate all visible top-level windows owned by the Revit process.
            EnumWindows((hWnd, _) =>
            {
                if (hWnd == mainHwnd || !IsWindowVisible(hWnd))
                {
                    return true;
                }

                if (GetWindowPid(hWnd) != processId)
                {
                    return true;
                }

                if (seen.Add(hWnd))
                {
                    candidateHandles.Add(hWnd);
                }

                return true;
            }, IntPtr.Zero);

            foreach (IntPtr hWnd in candidateHandles)
            {
                if (!LooksLikeDialogWindow(hWnd, mainHwnd, mainDisabled))
                {
                    continue;
                }

                RevitDialogInfo info = InspectWindow(hWnd, processId, mainDisabled);
                // Skip empty phantom/overlay windows that have neither buttons nor message text.
                if (info.Buttons.Count == 0 && info.Messages.Count == 0 && string.IsNullOrWhiteSpace(info.Title))
                {
                    continue;
                }

                results.Add(info);
            }

            return results;
        }

        public DialogActionResult ClickButton(int processId, long dialogHandle, RevitDialogButtonInfo button)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new DialogActionResult
                {
                    Success = false,
                    Action = "click",
                    Message = "Dialog interaction is only supported on Windows."
                };
            }

            IntPtr dialogHwnd = new IntPtr(dialogHandle);
            if (!IsWindow(dialogHwnd) || GetWindowPid(dialogHwnd) != processId)
            {
                return new DialogActionResult
                {
                    Success = false,
                    Action = "click",
                    Message = $"Dialog window 0x{dialogHandle:X} is no longer open or does not belong to Revit PID {processId}."
                };
            }

            // 1. Prefer Win32 PostMessage(BM_CLICK) when the button has its own HWND (works for MessageBox, TaskDialog, MFC).
            if (button.WindowHandle != 0)
            {
                IntPtr btnHwnd = new IntPtr(button.WindowHandle);
                if (IsWindow(btnHwnd) && IsWindowEnabled(btnHwnd) && GetWindowPid(btnHwnd) == processId)
                {
                    bool posted = PostMessage(btnHwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                    if (posted)
                    {
                        return new DialogActionResult
                        {
                            Success = true,
                            Action = "click",
                            ClickedButton = button,
                            Message = $"Clicked button '{button.Text}' (index {button.Index}) on dialog 0x{dialogHandle:X}."
                        };
                    }
                }
            }

            // 2. Fallback to COM UI Automation InvokePattern (for WPF/DirectUI buttons without a dedicated Win32 HWND).
            if (TryInvokeButtonViaUia(dialogHwnd, button.Text))
            {
                return new DialogActionResult
                {
                    Success = true,
                    Action = "click",
                    ClickedButton = button,
                    Message = $"Invoked button '{button.Text}' (index {button.Index}) via UI Automation on dialog 0x{dialogHandle:X}."
                };
            }

            return new DialogActionResult
            {
                Success = false,
                Action = "click",
                ClickedButton = button,
                Message = $"Failed to click button '{button.Text}' on dialog 0x{dialogHandle:X}."
            };
        }

        public DialogActionResult CloseDialog(int processId, long dialogHandle)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new DialogActionResult
                {
                    Success = false,
                    Action = "close",
                    Message = "Dialog interaction is only supported on Windows."
                };
            }

            IntPtr dialogHwnd = new IntPtr(dialogHandle);
            if (!IsWindow(dialogHwnd) || GetWindowPid(dialogHwnd) != processId)
            {
                return new DialogActionResult
                {
                    Success = false,
                    Action = "close",
                    Message = $"Dialog window 0x{dialogHandle:X} is no longer open or does not belong to Revit PID {processId}."
                };
            }

            bool posted = PostMessage(dialogHwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return new DialogActionResult
            {
                Success = posted,
                Action = "close",
                Message = posted
                    ? $"Sent WM_CLOSE to dialog 0x{dialogHandle:X}."
                    : $"Failed to send WM_CLOSE to dialog 0x{dialogHandle:X}."
            };
        }

        private static bool LooksLikeDialogWindow(IntPtr hWnd, IntPtr mainHwnd, bool mainDisabled)
        {
            if (!GetWindowRect(hWnd, out RECT rect))
            {
                return false;
            }

            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width < 40 || height < 30)
            {
                return false;
            }

            string className = GetClassNameSafe(hWnd);

            // Standard Win32 Dialog / MessageBox / TaskDialog
            if (string.Equals(className, "#32770", StringComparison.Ordinal))
            {
                return true;
            }

            // Skip known non-dialog Revit dockable/floating tool chrome when Revit is not modal-blocked
            uint exStyle = unchecked((uint)GetWindowLongPtr(hWnd, GWL_EXSTYLE).ToInt64());
            if ((exStyle & WS_EX_TOOLWINDOW) != 0 && !mainDisabled)
            {
                return false;
            }

            IntPtr owner = GetWindow(hWnd, GW_OWNER);
            if (owner != IntPtr.Zero && (mainHwnd == IntPtr.Zero || owner == mainHwnd || mainDisabled))
            {
                return true;
            }

            uint style = unchecked((uint)GetWindowLongPtr(hWnd, GWL_STYLE).ToInt64());
            if (mainDisabled && (style & WS_POPUP) != 0)
            {
                return true;
            }

            return false;
        }

        private static RevitDialogInfo InspectWindow(IntPtr hWnd, int processId, bool mainDisabled)
        {
            string title = GetWindowTextSafe(hWnd);
            string className = GetClassNameSafe(hWnd);
            IntPtr owner = GetWindow(hWnd, GW_OWNER);

            var messages = new List<string>();
            var messageSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buttons = new List<RevitDialogButtonInfo>();
            var buttonHwnds = new HashSet<long>();
            var buttonTexts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Fast Win32 child enumeration (covers MessageBox, TaskDialog buttons, MFC dialogs)
            EnumChildWindows(hWnd, (child, _) =>
            {
                if (!IsWindowVisible(child))
                {
                    return true;
                }

                string childClass = GetClassNameSafe(child);
                string rawText = GetWindowTextSafe(child);

                if (string.Equals(childClass, "Button", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsWindowEnabled(child))
                    {
                        string normalized = DialogButtonClassifier.NormalizeButtonText(rawText);
                        if (!string.IsNullOrEmpty(normalized) && buttonHwnds.Add(child.ToInt64()))
                        {
                            buttons.Add(new RevitDialogButtonInfo
                            {
                                Index = buttons.Count,
                                Text = normalized,
                                ControlId = GetDlgCtrlID(child),
                                WindowHandle = child.ToInt64()
                            });
                            buttonTexts.Add(normalized);
                        }
                    }
                }
                else if (IsTextControlClass(childClass))
                {
                    string trimmed = rawText.Trim();
                    if (!string.IsNullOrEmpty(trimmed) &&
                        !string.Equals(trimmed, title, StringComparison.OrdinalIgnoreCase) &&
                        messageSet.Add(trimmed))
                    {
                        messages.Add(trimmed);
                    }
                }

                return true;
            }, IntPtr.Zero);

            // 2. COM UI Automation pass (extracts DirectUIHWND TaskDialog instructions/content and WPF controls)
            TrySupplementWithUia(hWnd, title, messages, messageSet, buttons, buttonTexts);

            // Remove any message line that duplicates a button label
            messages.RemoveAll(m => buttonTexts.Contains(DialogButtonClassifier.NormalizeButtonText(m)));

            // Classify button safety once full message context is collected
            foreach (RevitDialogButtonInfo btn in buttons)
            {
                btn.IsDangerous = DialogButtonClassifier.IsButtonDangerous(btn.Text, title, messages);
            }

            return new RevitDialogInfo
            {
                WindowHandle = hWnd.ToInt64(),
                ProcessId = processId,
                Title = title,
                ClassName = className,
                IsModal = mainDisabled || string.Equals(className, "#32770", StringComparison.Ordinal) || owner != IntPtr.Zero,
                Messages = messages,
                Buttons = buttons
            };
        }

        private static bool IsTextControlClass(string className)
        {
            return string.Equals(className, "Static", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(className, "Edit", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(className, "SysLink", StringComparison.OrdinalIgnoreCase) ||
                   className.IndexOf("RichEdit", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void TrySupplementWithUia(
            IntPtr hWnd,
            string title,
            List<string> messages,
            HashSet<string> messageSet,
            List<RevitDialogButtonInfo> buttons,
            HashSet<string> buttonTexts)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? trueCond = null;
            IUIAutomationElementArray? elements = null;

            try
            {
                uia = (IUIAutomation)new CUIAutomation();
                root = uia.ElementFromHandle(hWnd);
                if (root == null) return;

                trueCond = uia.CreateTrueCondition();
                elements = root.FindAll(TreeScope.TreeScope_Subtree, trueCond);
                if (elements == null) return;

                int count = Math.Min(elements.Length, 250);
                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? el = null;
                    try
                    {
                        el = elements.GetElement(i);
                        if (el == null) continue;

                        int controlType = el.CurrentControlType;
                        string name = el.CurrentName ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        if (controlType == UIA_TextControlTypeId)
                        {
                            string trimmed = name.Trim();
                            if (!string.Equals(trimmed, title, StringComparison.OrdinalIgnoreCase) &&
                                messageSet.Add(trimmed))
                            {
                                messages.Add(trimmed);
                            }
                        }
                        else if (controlType == UIA_ButtonControlTypeId && el.CurrentIsEnabled != 0)
                        {
                            string normalized = DialogButtonClassifier.NormalizeButtonText(name);
                            if (!string.IsNullOrEmpty(normalized) && buttonTexts.Add(normalized))
                            {
                                buttons.Add(new RevitDialogButtonInfo
                                {
                                    Index = buttons.Count,
                                    Text = normalized,
                                    ControlId = 0,
                                    WindowHandle = el.CurrentNativeWindowHandle.ToInt64()
                                });
                            }
                        }
                    }
                    catch
                    {
                        // Individual UIA nodes can disappear mid-enumeration.
                    }
                    finally
                    {
                        ReleaseComObject(el);
                    }
                }
            }
            catch
            {
                // UIA is best-effort; Win32 results remain intact.
            }
            finally
            {
                ReleaseComObject(elements);
                ReleaseComObject(trueCond);
                ReleaseComObject(root);
                ReleaseComObject(uia);
            }
        }

        private static bool TryInvokeButtonViaUia(IntPtr dialogHwnd, string buttonText)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? trueCond = null;
            IUIAutomationElementArray? elements = null;

            try
            {
                uia = (IUIAutomation)new CUIAutomation();
                root = uia.ElementFromHandle(dialogHwnd);
                if (root == null) return false;

                trueCond = uia.CreateTrueCondition();
                elements = root.FindAll(TreeScope.TreeScope_Subtree, trueCond);
                if (elements == null) return false;

                string target = DialogButtonClassifier.NormalizeButtonText(buttonText);
                int count = Math.Min(elements.Length, 250);

                for (int i = 0; i < count; i++)
                {
                    IUIAutomationElement? el = null;
                    object? patternObj = null;
                    try
                    {
                        el = elements.GetElement(i);
                        if (el == null || el.CurrentControlType != UIA_ButtonControlTypeId || el.CurrentIsEnabled == 0)
                        {
                            continue;
                        }

                        string name = DialogButtonClassifier.NormalizeButtonText(el.CurrentName);
                        if (!string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        patternObj = el.GetCurrentPattern(UIA_InvokePatternId);
                        if (patternObj is IUIAutomationInvokePattern invokePattern)
                        {
                            invokePattern.Invoke();
                            return true;
                        }
                    }
                    catch
                    {
                        // Continue scanning if this element cannot be invoked.
                    }
                    finally
                    {
                        ReleaseComObject(patternObj);
                        ReleaseComObject(el);
                    }
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                ReleaseComObject(elements);
                ReleaseComObject(trueCond);
                ReleaseComObject(root);
                ReleaseComObject(uia);
            }

            return false;
        }

        private static void ReleaseComObject(object? obj)
        {
            if (obj != null && RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && Marshal.IsComObject(obj))
            {
                try { Marshal.ReleaseComObject(obj); } catch { }
            }
        }

        private static int GetWindowPid(IntPtr hWnd)
        {
            GetWindowThreadProcessId(hWnd, out uint pid);
            return unchecked((int)pid);
        }

        private static string GetWindowTextSafe(IntPtr hWnd)
        {
            int len = GetWindowTextLength(hWnd);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(Math.Min(len + 1, 4096));
            GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string GetClassNameSafe(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            int len = GetClassName(hWnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : string.Empty;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetLastActivePopup(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

        private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
            IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // Minimal COM interop declarations for Windows UI Automation (UIAutomationCore.dll)
        private enum TreeScope
        {
            TreeScope_Element = 1,
            TreeScope_Children = 2,
            TreeScope_Descendants = 4,
            TreeScope_Subtree = 7
        }

        [ComImport]
        [Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
        private class CUIAutomation
        {
        }

        [ComImport]
        [Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            void CompareElements();
            void CompareRuntimeIds();
            void GetRootElement();
            IUIAutomationElement? ElementFromHandle(IntPtr hwnd);
            void ElementFromPoint();
            void GetFocusedElement();
            void GetRootElementBuildCache();
            void ElementFromHandleBuildCache();
            void ElementFromPointBuildCache();
            void GetFocusedElementBuildCache();
            void CreateTreeWalker();
            void get_ControlViewWalker();
            void get_ContentViewWalker();
            void get_RawViewWalker();
            void get_RawViewCondition();
            void get_ControlViewCondition();
            void get_ContentViewCondition();
            void CreateCacheRequest();
            IUIAutomationCondition CreateTrueCondition();
        }

        [ComImport]
        [Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationCondition
        {
        }

        [ComImport]
        [Guid("14314595-B4BC-4055-95F2-58F2E42C9855")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElementArray
        {
            int Length { get; }
            IUIAutomationElement GetElement(int index);
        }

        [ComImport]
        [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void SetFocus();
            void GetRuntimeId();
            void FindFirst();
            IUIAutomationElementArray? FindAll(TreeScope scope, IUIAutomationCondition condition);
            void FindFirstBuildCache();
            void FindAllBuildCache();
            void BuildUpdatedCache();
            void GetCurrentPropertyValue();
            void GetCurrentPropertyValueEx();
            void GetCachedPropertyValue();
            void GetCachedPropertyValueEx();
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object? GetCurrentPatternAs();
            void GetCachedPatternAs();
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object? GetCurrentPattern(int patternId);
            void GetCachedPattern();
            void GetCachedParent();
            void GetCachedChildren();
            int CurrentProcessId { get; }
            int CurrentControlType { get; }
            string? CurrentLocalizedControlType { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentName { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentAcceleratorKey { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentAccessKey { [return: MarshalAs(UnmanagedType.BStr)] get; }
            int CurrentHasKeyboardFocus { get; }
            int CurrentIsKeyboardFocusable { get; }
            int CurrentIsEnabled { get; }
            string? CurrentAutomationId { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentClassName { [return: MarshalAs(UnmanagedType.BStr)] get; }
            string? CurrentHelpText { [return: MarshalAs(UnmanagedType.BStr)] get; }
            int CurrentCulture { get; }
            int CurrentIsControlElement { get; }
            int CurrentIsContentElement { get; }
            int CurrentIsPassword { get; }
            IntPtr CurrentNativeWindowHandle { get; }
        }

        [ComImport]
        [Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationInvokePattern
        {
            void Invoke();
        }
    }
}
