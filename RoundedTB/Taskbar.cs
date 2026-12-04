using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Newtonsoft.Json;



namespace RoundedTB
{
    class Taskbar
    {
        /// <summary>
        /// Checks if the taskbar is centred.
        /// </summary>
        /// <returns>
        /// A bool indicating if the taskbar is centred.
        /// </returns>
        public static bool CheckIfCentred()
        {
            bool retVal;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced"))
                {
                    // Windows only writes TaskbarAl once the user changes it; when missing, Windows 11 defaults to centred and Windows 10 to left
                    if (key != null && key.GetValue("TaskbarAl") == null)
                    {
                        retVal = UsesXamlTaskbar;
                    }
                    else if (key != null)
                    {
                        int val = (int)key.GetValue("TaskbarAl");

                        if (val == 1)
                        {
                            retVal = true;
                        }
                        else
                        {
                            retVal = false;
                        }
                    }
                    else
                    {
                        retVal = false;
                    }
                }
            }
            catch (Exception)
            {
                return false;
            }
            return retVal;
        }

        /// <summary>
        /// Compares two taskbars' rects to see if they've changed
        /// </summary>
        /// <returns>
        /// a bool indicating if the taskbar's, applist's, and tray's rects rects have changed.
        /// </returns>
        public static bool TaskbarRefreshRequired(Types.Taskbar currentTB, Types.Taskbar newTB, bool isDynamic)
        {
            // REMINDER: newTB will only have rect & hwnd info. Everything else will be null.


            bool taskbarRectChanged = true;
            bool appListRectChanged = true;
            bool trayRectChanged = true;

            if (
                currentTB.TaskbarRect.Left == newTB.TaskbarRect.Left &&
                currentTB.TaskbarRect.Top == newTB.TaskbarRect.Top &&
                currentTB.TaskbarRect.Right == newTB.TaskbarRect.Right &&
                currentTB.TaskbarRect.Bottom == newTB.TaskbarRect.Bottom)
            {
                taskbarRectChanged = false;
            }
            if (
                currentTB.AppListRect.Left == newTB.AppListRect.Left &&
                currentTB.AppListRect.Top == newTB.AppListRect.Top &&
                currentTB.AppListRect.Right == newTB.AppListRect.Right &&
                currentTB.AppListRect.Bottom == newTB.AppListRect.Bottom)
            {
                appListRectChanged = false;
            }
            if (
                currentTB.TrayRect.Left == newTB.TrayRect.Left &&
                currentTB.TrayRect.Top == newTB.TrayRect.Top &&
                currentTB.TrayRect.Right == newTB.TrayRect.Right &&
                currentTB.TrayRect.Bottom == newTB.TrayRect.Bottom)
            {
                trayRectChanged = false;
            }

            if (isDynamic && (taskbarRectChanged || appListRectChanged || trayRectChanged))
            {
                return true;
            }
            else if (!isDynamic && taskbarRectChanged)
            {
                return true;
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// Gets the rects of the three components of the taskbar from their respective handles.
        /// </summary>
        /// <returns>
        /// a partial Taskbar containing just rects and handles.
        /// </returns>
        public static Types.Taskbar GetQuickTaskbarRects(IntPtr taskbarHwnd, IntPtr trayHwnd, IntPtr appListHwnd, bool isCentred, bool measureButtons, out bool measureFailed)
        {
            measureFailed = false;
            LocalPInvoke.GetWindowRect(taskbarHwnd, out LocalPInvoke.RECT taskbarRectCheck);
            LocalPInvoke.GetWindowRect(trayHwnd, out LocalPInvoke.RECT trayRectCheck);
            LocalPInvoke.GetWindowRect(appListHwnd, out LocalPInvoke.RECT appListRectCheck);

            // On the Windows 11 XAML taskbar the legacy windows above no longer match what's drawn, so measure the real buttons instead
            // Only dynamic mode needs them, and UI Automation queries cost Explorer some work on every loop
            if (measureButtons && UsesXamlTaskbar)
            {
                if (TryGetXamlTaskbarRectsTimed(taskbarHwnd, taskbarRectCheck, isCentred, out LocalPInvoke.RECT xamlAppList, out LocalPInvoke.RECT xamlTray))
                {
                    appListRectCheck = xamlAppList;
                    if (xamlTray.Right > xamlTray.Left)
                    {
                        trayRectCheck = xamlTray;
                    }
                }
                else
                {
                    // The legacy app list window is stale on Windows 11 (it only spans a few buttons), so its size must never be applied
                    measureFailed = true;
                }
            }

            return new Types.Taskbar()
            {
                TaskbarHwnd = taskbarHwnd,
                TrayHwnd = trayHwnd,
                AppListHwnd = appListHwnd,
                TaskbarRect = taskbarRectCheck,
                TrayRect = trayRectCheck,
                AppListRect = appListRectCheck
            };
        }

        private static readonly Lazy<bool> isXamlTaskbar = new Lazy<bool>(() =>
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    return Convert.ToInt32(key.GetValue("CurrentBuild").ToString()) >= 21996;
                }
            }
            catch (Exception)
            {
                return false;
            }
        });

        /// <summary>
        /// True on Windows 11, where the taskbar is drawn with XAML and the legacy child windows can't be trusted for sizes.
        /// </summary>
        public static bool UsesXamlTaskbar => isXamlTaskbar.Value;

        // Extra space, in logical pixels, kept on each side of the measured app buttons
        private const int XamlAppListPadding = 4;

        // A normal query takes under 20 ms; Explorer can stall UI Automation (e.g. while an elevation prompt is up), and the loop must not freeze with it
        private const int XamlMeasureTimeoutMs = 500;
        private static readonly object xamlMeasureLock = new object();
        private static Task stalledXamlMeasure;

        /// <summary>
        /// Why the last UI Automation measurement failed, for the log. Null once a measurement succeeds.
        /// </summary>
        public static string LastXamlError { get; private set; }

        /// <summary>
        /// True when the last measurement failed only because the buttons are hidden, as they are while the Start menu is open: the taskbar keeps its shape then.
        /// </summary>
        public static bool LastXamlButtonsHidden { get; private set; }

        /// <summary>
        /// Runs TryGetXamlTaskbarRects with a time limit, so a stalled UI Automation call can't freeze the taskbar loop.
        /// </summary>
        /// <returns>
        /// a bool indicating if the app list could be measured in time.
        /// </returns>
        public static bool TryGetXamlTaskbarRectsTimed(IntPtr taskbarHwnd, LocalPInvoke.RECT taskbarRect, bool isCentred, out LocalPInvoke.RECT appListRect, out LocalPInvoke.RECT trayRect)
        {
            appListRect = new LocalPInvoke.RECT();
            trayRect = new LocalPInvoke.RECT();

            LastXamlButtonsHidden = false;
            Task<Tuple<bool, LocalPInvoke.RECT, LocalPInvoke.RECT>> measure;
            lock (xamlMeasureLock)
            {
                // Don't pile up queries behind one that is still stuck
                if (stalledXamlMeasure != null && !stalledXamlMeasure.IsCompleted)
                {
                    LastXamlError = "UI Automation is still stuck on an earlier query";
                    return false;
                }
                stalledXamlMeasure = null;

                measure = Task.Run(() =>
                {
                    bool ok = TryGetXamlTaskbarRects(taskbarHwnd, taskbarRect, isCentred, out LocalPInvoke.RECT a, out LocalPInvoke.RECT t);
                    return Tuple.Create(ok, a, t);
                });

                if (!measure.Wait(XamlMeasureTimeoutMs))
                {
                    stalledXamlMeasure = measure;
                    LastXamlError = $"UI Automation took longer than {XamlMeasureTimeoutMs} ms";
                    return false;
                }
            }

            if (!measure.Result.Item1)
            {
                return false;
            }
            appListRect = measure.Result.Item2;
            trayRect = measure.Result.Item3;
            LastXamlError = null;
            return true;
        }

        /// <summary>
        /// Measures the Windows 11 taskbar's app buttons and tray icons through UI Automation.
        /// </summary>
        /// <returns>
        /// a bool indicating if the app list could be measured. trayRect is empty if no tray icons were found.
        /// </returns>
        public static bool TryGetXamlTaskbarRects(IntPtr taskbarHwnd, LocalPInvoke.RECT taskbarRect, bool isCentred, out LocalPInvoke.RECT appListRect, out LocalPInvoke.RECT trayRect)
        {
            appListRect = new LocalPInvoke.RECT();
            trayRect = new LocalPInvoke.RECT();

            if (!UsesXamlTaskbar || taskbarHwnd == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                AutomationElement root = AutomationElement.FromHandle(taskbarHwnd);
                CacheRequest cacheRequest = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
                cacheRequest.Add(AutomationElement.ClassNameProperty);
                cacheRequest.Add(AutomationElement.AutomationIdProperty);
                cacheRequest.Add(AutomationElement.BoundingRectangleProperty);
                cacheRequest.Add(AutomationElement.NativeWindowHandleProperty);

                AutomationElementCollection elements;
                using (cacheRequest.Activate())
                {
                    elements = root.FindAll(TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition);
                }

                int taskbarWidth = taskbarRect.Right - taskbarRect.Left;
                bool foundApps = false, foundTray = false;
                double appLeft = 0, appRight = 0, trayLeft = 0, trayRight = 0;

                foreach (AutomationElement element in elements)
                {
                    // Legacy windows (TrayNotifyWnd, MSTaskSwWClass...) have their own handle and stale sizes: only XAML elements are trusted
                    if (element.Cached.NativeWindowHandle != 0)
                    {
                        continue;
                    }

                    Rect bounds = element.Cached.BoundingRectangle;
                    if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Width >= taskbarWidth / 2.0)
                    {
                        continue; // Hidden elements and whole-taskbar containers
                    }
                    if (bounds.Right <= taskbarRect.Left || bounds.Left >= taskbarRect.Right)
                    {
                        continue; // Off this taskbar
                    }

                    string className = element.Cached.ClassName ?? "";
                    string automationId = element.Cached.AutomationId ?? "";

                    if (className.StartsWith("SystemTray."))
                    {
                        trayLeft = foundTray ? Math.Min(trayLeft, bounds.Left) : bounds.Left;
                        trayRight = foundTray ? Math.Max(trayRight, bounds.Right) : bounds.Right;
                        foundTray = true;
                        continue;
                    }

                    // When centred, the widgets button sits alone at the far left and would stretch the region across the taskbar
                    if (isCentred && (automationId == "WidgetsButton" || className.Contains("AugmentedEntryPoint")))
                    {
                        continue;
                    }

                    appLeft = foundApps ? Math.Min(appLeft, bounds.Left) : bounds.Left;
                    appRight = foundApps ? Math.Max(appRight, bounds.Right) : bounds.Right;
                    foundApps = true;
                }

                if (!foundApps)
                {
                    LastXamlError = "UI Automation returned no taskbar buttons";
                    LastXamlButtonsHidden = true;
                    return false;
                }

                // A centred list is symmetric around the taskbar's middle: if the query caught the buttons mid-animation or only partly, the side that reaches further wins
                if (isCentred)
                {
                    appRight = Math.Max(appRight, taskbarRect.Left + taskbarRect.Right - appLeft);
                }

                int padding = Convert.ToInt32(XamlAppListPadding * Convert.ToDouble(LocalPInvoke.GetDpiForWindow(taskbarHwnd)) / 96.00);
                appListRect = new LocalPInvoke.RECT
                {
                    Left = Math.Max(taskbarRect.Left, Convert.ToInt32(Math.Floor(appLeft)) - padding),
                    Top = taskbarRect.Top,
                    Right = Math.Min(taskbarRect.Right, Convert.ToInt32(Math.Ceiling(appRight)) + padding),
                    Bottom = taskbarRect.Bottom
                };

                if (foundTray)
                {
                    trayRect = new LocalPInvoke.RECT
                    {
                        Left = Convert.ToInt32(Math.Floor(trayLeft)),
                        Top = taskbarRect.Top,
                        Right = Math.Min(taskbarRect.Right, Convert.ToInt32(Math.Ceiling(trayRight))),
                        Bottom = taskbarRect.Bottom
                    };
                }
                return true;
            }
            catch (Exception ex)
            {
                // UI Automation can fail while Explorer restarts or while the buttons are being rebuilt
                LastXamlError = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        public static void ResetTaskbar(Types.Taskbar taskbar, Types.Settings settings)
        {
            LocalPInvoke.SetWindowRgn(taskbar.TaskbarHwnd, IntPtr.Zero, true);
            if (settings.CompositionCompat)
            {
                Interaction.UpdateTranslucentTB(taskbar.TaskbarHwnd);
            }
        }

        /// <summary>
        /// Creates a basic region for a specific taskbar and applies it.
        /// </summary>
        /// <returns>
        /// a bool indicating success.
        /// </returns>
        public static bool UpdateSimpleTaskbar(Types.Taskbar taskbar, Types.Settings settings)
        {
            try
            {
                // If independent margins are disabled, set all four margins to the same value
                if (settings.MarginBasic != -384)
                {
                    settings.MarginLeft = settings.MarginBasic;
                    settings.MarginTop = settings.MarginBasic;
                    settings.MarginRight = settings.MarginBasic;
                    settings.MarginBottom = settings.MarginBasic;
                }

                // Create an effective region to be applied to the taskbar
                Types.EffectiveRegion taskbarEffectiveRegion = new Types.EffectiveRegion
                {
                    CornerRadius = Convert.ToInt32(settings.CornerRadius * taskbar.ScaleFactor),
                    Top = Convert.ToInt32(settings.MarginTop * taskbar.ScaleFactor),
                    Left = Convert.ToInt32(settings.MarginLeft * taskbar.ScaleFactor),
                    Width = Convert.ToInt32(taskbar.TaskbarRect.Right - taskbar.TaskbarRect.Left - (settings.MarginRight * taskbar.ScaleFactor)) + 1,
                    Height = Convert.ToInt32(taskbar.TaskbarRect.Bottom - taskbar.TaskbarRect.Top - (settings.MarginBottom * taskbar.ScaleFactor)) + 1
                };

                IntPtr region = LocalPInvoke.CreateRoundRectRgn(taskbarEffectiveRegion.Left, taskbarEffectiveRegion.Top, taskbarEffectiveRegion.Width, taskbarEffectiveRegion.Height, taskbarEffectiveRegion.CornerRadius, taskbarEffectiveRegion.CornerRadius);
                LocalPInvoke.SetWindowRgn(taskbar.TaskbarHwnd, region, true);
                if (settings.CompositionCompat)
                {
                    Interaction.UpdateTranslucentTB(taskbar.TaskbarHwnd);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Creates a dynamic region for a specific taskbar and applies it.
        /// </summary>
        /// <returns>
        /// a bool indicating success.
        /// </returns>
        public static bool UpdateDynamicTaskbar(Types.Taskbar taskbar, Types.Settings settings)
        {
            try
            {
                IntPtr mainRegion;
                IntPtr finalRegion = LocalPInvoke.CreateRoundRectRgn(1, 1, 1, 1, 0, 0);
                int centredDistanceFromEdge = 0;

                // If independent margins are disabled, set all four margins to the same value
                if (settings.MarginBasic != -384)
                {
                    settings.MarginLeft = settings.MarginBasic;
                    settings.MarginTop = settings.MarginBasic;
                    settings.MarginRight = settings.MarginBasic;
                    settings.MarginBottom = settings.MarginBasic;
                }

                // Create an effective region to be applied to the taskbar for the applist
                Types.EffectiveRegion taskbarEffectiveRegion = new Types.EffectiveRegion
                {
                    CornerRadius = Convert.ToInt32(settings.CornerRadius * taskbar.ScaleFactor),
                    Top = Convert.ToInt32(settings.MarginTop * taskbar.ScaleFactor),
                    Left = Convert.ToInt32(settings.MarginLeft * taskbar.ScaleFactor),
                    Width = Convert.ToInt32(taskbar.TaskbarRect.Right - taskbar.TaskbarRect.Left - (settings.MarginRight * taskbar.ScaleFactor)) + 1,
                    Height = Convert.ToInt32(taskbar.TaskbarRect.Bottom - taskbar.TaskbarRect.Top - (settings.MarginBottom * taskbar.ScaleFactor)) + 1
                };

                // Create an effective region to be applied to the taskbar for the applist
                Types.EffectiveRegion centredEffectiveRegion = new Types.EffectiveRegion
                {
                    CornerRadius = Convert.ToInt32(settings.CornerRadius * taskbar.ScaleFactor),
                    Top = Convert.ToInt32(settings.MarginTop * taskbar.ScaleFactor),
                    Left = Convert.ToInt32(settings.MarginRight * taskbar.ScaleFactor) - 1,
                    Width = Convert.ToInt32(taskbar.TaskbarRect.Right - taskbar.TaskbarRect.Left - (settings.MarginRight * taskbar.ScaleFactor)) + 1,
                    Height = Convert.ToInt32(taskbar.TaskbarRect.Bottom - taskbar.TaskbarRect.Top - (settings.MarginBottom * taskbar.ScaleFactor)) + 1
                };

                // Create an effective region to be applied to the taskbar for the tray
                Types.EffectiveRegion trayEffectiveRegion = new Types.EffectiveRegion
                {
                    CornerRadius = Convert.ToInt32(settings.CornerRadius * taskbar.ScaleFactor),
                    Top = Convert.ToInt32(settings.MarginTop * taskbar.ScaleFactor),
                    Left = Convert.ToInt32(taskbar.ScaleFactor), // Disable custom margin for taskbar left as there's no "padding" provided by Windows and always looks weird as soon as you trim it.
                    Width = Convert.ToInt32(taskbar.TaskbarRect.Right - taskbar.TaskbarRect.Left - (settings.MarginLeft * taskbar.ScaleFactor)) + 1,
                    Height = Convert.ToInt32(taskbar.TaskbarRect.Bottom - taskbar.TaskbarRect.Top - (settings.MarginBottom * taskbar.ScaleFactor)) + 1
                };

                centredDistanceFromEdge = taskbar.TaskbarRect.Right - taskbar.AppListRect.Right - Convert.ToInt32(2 * taskbar.ScaleFactor);

                // If on Windows 10, add an extra 20 logical pixels for the grabhandle
                if (!settings.IsWindows11)
                {
                    centredDistanceFromEdge -= Convert.ToInt32(20 * taskbar.ScaleFactor);
                }

                // Create region for if the taskbar is centred by take the right-to-right distance (centredDistanceFromEdge) off from both sides, as well as the margin
                if (settings.IsCentred)
                {
                    mainRegion = LocalPInvoke.CreateRoundRectRgn(
                        centredDistanceFromEdge + centredEffectiveRegion.Left,
                        centredEffectiveRegion.Top,
                        centredEffectiveRegion.Width - centredDistanceFromEdge,
                        centredEffectiveRegion.Height,
                        centredEffectiveRegion.CornerRadius,
                        centredEffectiveRegion.CornerRadius
                        );
                }

                // Create a region for if the taskbar is left-aligned, right-to-right distance (centredDistanceFromEdge) off from the right-hand side, as well as the margin
                else
                {

                    mainRegion = LocalPInvoke.CreateRoundRectRgn(
                        taskbarEffectiveRegion.Left,
                        taskbarEffectiveRegion.Top,
                        taskbarEffectiveRegion.Width - centredDistanceFromEdge,
                        taskbarEffectiveRegion.Height,
                        taskbarEffectiveRegion.CornerRadius,
                        taskbarEffectiveRegion.CornerRadius
                        );
                }

                // If the user has it enabled and the tray handle isn't null, create a region for the system tray and merge it with the taskbar region
                if (settings.ShowTray && taskbar.TrayHwnd != IntPtr.Zero)
                {
                    IntPtr trayRegion = LocalPInvoke.CreateRoundRectRgn(
                        taskbar.TrayRect.Left - taskbar.TaskbarRect.Left - trayEffectiveRegion.Left, // Regions are relative to the taskbar window, not the screen
                        trayEffectiveRegion.Top,
                        trayEffectiveRegion.Width,
                        trayEffectiveRegion.Height,
                        trayEffectiveRegion.CornerRadius,
                        trayEffectiveRegion.CornerRadius
                        );

                    LocalPInvoke.CombineRgn(finalRegion, trayRegion, mainRegion, 2);
                    mainRegion = finalRegion;
                }

                // Apply the final region to the taskbar
                LocalPInvoke.SetWindowRgn(taskbar.TaskbarHwnd, mainRegion, true);
                if (settings.CompositionCompat)
                {
                    Interaction.UpdateTranslucentTB(taskbar.TaskbarHwnd);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }

        }

        /// <summary>
        /// Checks if there are any new taskbars, or if any taskbars are no longer present.
        /// </summary>
        /// <returns>
        /// a bool indicating success.
        /// </returns>
        public static bool TaskbarCountOrHandleChanged(int taskbarCount, IntPtr mainTaskbarHandle)
        {
            List<IntPtr> currentTaskbars = new List<IntPtr>();
            bool otherTaskbarsExist = true;
            IntPtr hwndPrevious = IntPtr.Zero;
            currentTaskbars.Add(LocalPInvoke.FindWindowExA(IntPtr.Zero, hwndPrevious, "Shell_TrayWnd", null));

            if (currentTaskbars[0] == IntPtr.Zero)
            {
                return false;
            }

            if (currentTaskbars[0] != mainTaskbarHandle)
            {
                return true;
            }

            while (otherTaskbarsExist)
            {
                IntPtr hwndCurrent = LocalPInvoke.FindWindowExA(IntPtr.Zero, hwndPrevious, "Shell_SecondaryTrayWnd", null);
                hwndPrevious = hwndCurrent;

                if (hwndCurrent == IntPtr.Zero)
                {
                    otherTaskbarsExist = false;
                }
                else
                {
                    currentTaskbars.Add(hwndCurrent);
                }
            }
            if (currentTaskbars.Count != taskbarCount)
            {
                return true;
            }
            return false;
        }

        public static bool CheckDynamicUpdateIsValid(Types.Taskbar currentTB, Types.Taskbar newTB)
        {
            // REMINDER: newTB will only have rect & hwnd info. Everything else will be null.

            // Check if either of the supplied taskbars are null
            if (currentTB == null || newTB == null)
            {
                return false;
            }

            // Check if the taskbar handles are different
            if (currentTB.TaskbarHwnd != newTB.TaskbarHwnd)
            {
                return false;
            }

            // Get width of app list. Not strictly necessary as the applist is always measured from the left but doing so just in case
            int newAppListWidth = newTB.AppListRect.Right - newTB.AppListRect.Left;
            int currentAppListWidth = currentTB.AppListRect.Right - currentTB.AppListRect.Left;

            if (newTB.AppListRect.Right >= newTB.TrayRect.Left && newTB.TrayRect.Left != 0)
            {
                return false;
            }

            if (newAppListWidth == newTB.TrayRect.Left && newTB.TrayRect.Left != 0)
            {
                return false;
            }

            if (newAppListWidth <= 20 * currentTB.ScaleFactor && newAppListWidth != 0)
            {
                return false;
            }

            if (newAppListWidth >= newTB.TaskbarRect.Right - newTB.TaskbarRect.Left && newAppListWidth != 0)
            {
                return false;
            }

            Debug.WriteLine($"Old width: {currentAppListWidth}\nNew width: {newAppListWidth}");
            return true;
        }

        /// <summary>
        /// Collects information on any currently-present taskbars.
        /// </summary>
        /// <returns>
        /// A list of taskbars populated with information about their size, handles etc.
        /// </returns>
        public static List<Types.Taskbar> GenerateTaskbarInfo()
        {
            List<Types.Taskbar> retVal = new List<Types.Taskbar>();

            IntPtr hwndMain = LocalPInvoke.FindWindowExA(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null); // Find main taskbar
            LocalPInvoke.GetWindowRect(hwndMain, out LocalPInvoke.RECT rectMain); // Get the RECT of the main taskbar
            IntPtr hrgnMain = IntPtr.Zero; // Set recovery region to IntPtr.Zero
            IntPtr hwndTray = LocalPInvoke.FindWindowExA(hwndMain, IntPtr.Zero, "TrayNotifyWnd", null); // Get handle to the main taskbar's tray
            LocalPInvoke.GetWindowRect(hwndTray, out LocalPInvoke.RECT rectTray); // Get the RECT for the main taskbar's tray
            IntPtr hwndAppList = LocalPInvoke.FindWindowExA(LocalPInvoke.FindWindowExA(hwndMain, IntPtr.Zero, "ReBarWindow32", null), IntPtr.Zero, "MSTaskSwWClass", null); // Get the handle to the main taskbar's app list
            LocalPInvoke.GetWindowRect(hwndAppList, out LocalPInvoke.RECT rectAppList);// Get the RECT for the main taskbar's app list
            if (TryGetXamlTaskbarRectsTimed(hwndMain, rectMain, CheckIfCentred(), out LocalPInvoke.RECT xamlAppList, out LocalPInvoke.RECT xamlTray)) // Windows 11: measure the real buttons
            {
                rectAppList = xamlAppList;
                if (xamlTray.Right > xamlTray.Left)
                {
                    rectTray = xamlTray;
                }
            }

            retVal.Add(new Types.Taskbar
            {
                TaskbarHwnd = hwndMain,
                TrayHwnd = hwndTray,
                AppListHwnd = hwndAppList,
                TaskbarRect = rectMain,
                TrayRect = rectTray,
                AppListRect = rectAppList,
                RecoveryHrgn = hrgnMain,
                ScaleFactor = Convert.ToDouble(LocalPInvoke.GetDpiForWindow(hwndMain)) / 96.00,
                TaskbarRes = $"{rectMain.Right - rectMain.Left} x {rectMain.Bottom - rectMain.Top}",
                Ignored = false
            });

            bool i = true;
            IntPtr hwndPrevious = IntPtr.Zero;
            while (i)
            {
                IntPtr hwndCurrent = LocalPInvoke.FindWindowExA(IntPtr.Zero, hwndPrevious, "Shell_SecondaryTrayWnd", null);
                hwndPrevious = hwndCurrent;

                if (hwndCurrent == IntPtr.Zero)
                {
                    i = false;
                }
                else
                {
                    LocalPInvoke.GetWindowRect(hwndCurrent, out LocalPInvoke.RECT rectCurrent);
                    LocalPInvoke.GetWindowRgn(hwndCurrent, out IntPtr hrgnCurrent);
                    IntPtr hwndSecTray = LocalPInvoke.FindWindowExA(hwndCurrent, IntPtr.Zero, "TrayNotifyWnd", null); // Get handle to this secondary taskbar's tray
                    LocalPInvoke.GetWindowRect(hwndTray, out LocalPInvoke.RECT rectSecTray); // Get the RECT for this secondary taskbar's tray
                    IntPtr hwndSecAppList = LocalPInvoke.FindWindowExA(LocalPInvoke.FindWindowExA(hwndCurrent, IntPtr.Zero, "WorkerW", null), IntPtr.Zero, "MSTaskListWClass", null); // Get the handle to the main taskbar's app list
                    LocalPInvoke.GetWindowRect(hwndSecAppList, out LocalPInvoke.RECT rectSecAppList);// Get the RECT for this secondary taskbar's app list
                    if (TryGetXamlTaskbarRectsTimed(hwndCurrent, rectCurrent, CheckIfCentred(), out LocalPInvoke.RECT xamlSecAppList, out _)) // Windows 11: measure the real buttons
                    {
                        rectSecAppList = xamlSecAppList;
                    }
                    retVal.Add(new Types.Taskbar
                    {
                        TaskbarHwnd = hwndCurrent,
                        TrayHwnd = hwndSecTray,
                        AppListHwnd = hwndSecAppList,
                        TaskbarRect = rectCurrent,
                        TrayRect = rectSecTray,
                        AppListRect = rectSecAppList,
                        RecoveryHrgn = hrgnCurrent,
                        ScaleFactor = Convert.ToDouble(LocalPInvoke.GetDpiForWindow(hwndCurrent)) / 96.00,
                        TaskbarRes = $"{rectCurrent.Right - rectCurrent.Left} x {rectCurrent.Bottom - rectCurrent.Top}",
                        Ignored = false
                    });
                }
            }

            //foreach (var tb in retVal)
            //{
            //    TaskbarShouldBeFilled(tb.TaskbarHwnd);
            //}
            return retVal;
        }

        public static bool TaskbarShouldBeFilled(IntPtr taskbarHwnd, Types.Settings settings)
        {
            bool retVal = false;

            if (settings.FillOnMaximise)
            {
                // Attempt to check for if alt+tab/task switcher is open (Windows 11 only)
                IntPtr topHwnd = LocalPInvoke.WindowFromPoint(new LocalPInvoke.POINT() { x = 0, y = 0 });
                StringBuilder windowClass = new StringBuilder(1024);
                try
                {
                    LocalPInvoke.GetClassName(topHwnd, windowClass, 1024);

                    if (windowClass.ToString() == "XamlExplorerHostIslandWindow" && settings.FillOnTaskSwitch)
                    {
                        return true;
                    }
                }
                catch (Exception) { }

                List<IntPtr> windowList = Interaction.GetTopLevelWindows();
                foreach (IntPtr windowHwnd in windowList)
                {
                    if (LocalPInvoke.IsWindowVisible(windowHwnd))
                    {
                        if (LocalPInvoke.MonitorFromWindow(taskbarHwnd, 2) == LocalPInvoke.MonitorFromWindow(windowHwnd, 2))
                        {
                            LocalPInvoke.DwmGetWindowAttribute(windowHwnd, LocalPInvoke.DWMWINDOWATTRIBUTE.Cloaked, out bool isCloaked, 0x4);
                            if (!isCloaked)
                            {
                                LocalPInvoke.WINDOWPLACEMENT lpwndpl = new LocalPInvoke.WINDOWPLACEMENT();
                                LocalPInvoke.GetWindowPlacement(windowHwnd, ref lpwndpl);
                                if (lpwndpl.ShowCmd == LocalPInvoke.ShowWindowCommands.ShowMaximized)
                                {
                                    retVal = true;
                                }
                            }
                        }
                    }
                }
            }

            return retVal;
        }
    }
}
