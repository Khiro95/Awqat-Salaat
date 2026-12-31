using AwqatSalaat.Helpers;
using AwqatSalaat.Interop;
using AwqatSalaat.WinUI.Controls;
using AwqatSalaat.WinUI.Helpers;
using AwqatSalaat.WinUI.Views;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Windows.Graphics;

namespace AwqatSalaat.WinUI
{
    internal class TaskBarWidget : IDisposable
    {
        private const string WidgetsButtonAutomationId = "WidgetsButton";
        private const int DefaultWidgetHostWidth = 126; // 118 for the button (2 for borders) + 4 for left margin + 4 for right margin
        private const int DefaultWidgetHostHeight = 90; // 82 for the button (2 for borders) + 4 for top margin + 4 for bottom margin
        private const int CompactWidgetHostWidth = 70; // 62 for the button (2 for borders) + 4 for left margin + 4 for right margin
        private const int CompactWidgetHostHeight = 50; // 42 for the button (2 for borders) + 4 for top margin + 4 for bottom margin
        private const int CompactFullWidgetHostWidth = 210; // 202 for the button (2 for borders) + 4 for left margin + 4 for right margin

        private static readonly bool IsRtlUI = System.Globalization.CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;
        private static readonly string SecondaryClockClassName = SystemInfos.IsWindows10 ? "ClockButton" : "SystemTray.OmniButton";
        private static readonly string SecondaryClockClassNameAlt = "SystemTray.AccentButton";

        private static int instancesCount;

        private readonly double dpiScale;

        private readonly IntPtr hwndShell;
        private readonly IntPtr hwndTrayNotify;
        private readonly IntPtr hwndReBar;
        private readonly string WidgetClassName = "AwqatSalaatWidgetWinRT";
        private readonly string displayPath;
        private readonly bool isMain;

        private readonly TaskbarStructureWatcher taskbarWatcher;

        private IntPtr hwnd;
        private AppWindow appWindow;
        private WidgetSummary widgetSummary;
        private DesktopWindowXamlSource host;
        private WndProc wndProc;
        private int WidgetHostWidth;
        private int WidgetHostHeight;
        private int currentOffsetX = int.MinValue;
        private int currentOffsetY = 0;
        private bool isTaskbarHorizontal;
        private bool isDragging;
        private int draggingInnerOffsetX;
        private int lastCursorPositionX;
        private int draggingInnerOffsetY;
        private int lastCursorPositionY;
        private bool initialized;
        private bool destroyed;
        private bool disposedValue;

        public IntPtr Handle => hwnd != IntPtr.Zero ? hwnd : throw new InvalidOperationException("The widget is not initialized.");
        public DisplayEntity Display => DisplayHelper.AvailableDisplays.SingleOrDefault(d => d.Display.DevicePath == displayPath);
        public string DisplayPath => displayPath;
        // When the widget is shown on many displays, only the main one is responsible for sounds and toast notifications
        public bool IsMain => isMain;

        public event EventHandler Destroying;
        public event EventHandler ManualPositionChanged;

        public TaskBarWidget(DisplayEntity display, bool isMain = true)
        {
            this.isMain = isMain;
            displayPath = display.Display.DevicePath;

            // Each instance needs its own window class because the class is bound to the instance's window procedure
            int instanceNumber = System.Threading.Interlocked.Increment(ref instancesCount);

            if (instanceNumber > 1)
            {
                WidgetClassName += "_" + instanceNumber;
            }

            (hwndShell, hwndReBar, hwndTrayNotify) = DisplayHelper.GetTaskbarFromDisplay(display);

            dpiScale = display.Dpi / 96d;
            WidgetHostWidth = (int)Math.Ceiling(dpiScale * DefaultWidgetHostWidth);
            WidgetHostHeight = (int)Math.Ceiling(dpiScale * DefaultWidgetHostHeight);
            Log.Debug($"Widget constructor: Display={display.Display.DevicePath}, DPI={display.Dpi}, Width={WidgetHostWidth}, Taskbar RTL={IsRtlUI}");

            taskbarWatcher = new TaskbarStructureWatcher(hwndShell, hwndReBar);
            taskbarWatcher.TaskbarChangedNotificationStarted += TaskbarWatcher_TaskbarChangedNotificationStarted;
            taskbarWatcher.TaskbarChangedNotificationCompleted += TaskbarWatcher_TaskbarChangedNotificationCompleted;

            // Workaround for issues caused by Start11 v2
            var hwndStart11Taskbar = User32.FindWindowEx(hwndShell, IntPtr.Zero, "#32770", "SDTaskbar");

            if (hwndStart11Taskbar != IntPtr.Zero)
            {
                WidgetClassName = "#32770";
            }
        }

        public void Initialize()
        {
            Log.Information("Initializing widget host");
            host = new DesktopWindowXamlSource();

            hwnd = CreateHostWindow(hwndShell);

            var id = Win32Interop.GetWindowIdFromWindow(hwnd);

            appWindow = AppWindow.GetFromWindowId(id);
            appWindow.IsShownInSwitchers = false;
            appWindow.Destroying += AppWindow_Destroying;

            isTaskbarHorizontal = SystemInfos.IsTaskBarHorizontal();

            ResizeHost();

            if (!isTaskbarHorizontal)
            {
                currentOffsetY = int.MinValue;
            }

            host.Initialize(id);
            host.SiteBridge.ResizePolicy = Microsoft.UI.Content.ContentSizePolicy.ResizeContentToParentWindow;
            widgetSummary = new WidgetSummary(isMain);
            widgetSummary.DisplayModeChanged += WidgetSummary_DisplayModeChanged;
            host.Content = new GridEx
            {
                Children = { widgetSummary },
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent)
            };

            InjectIntoTaskbar();

            UpdatePositionImpl(TaskbarChangeReason.None);

            initialized = true;
            Log.Information("Widget host initialization done");
        }

        private void ResizeHost()
        {
            User32.GetWindowRect(hwndShell, out RECT taskbarRect);

            if (isTaskbarHorizontal)
            {
                appWindow.ResizeClient(new SizeInt32(WidgetHostWidth, taskbarRect.bottom - taskbarRect.top));
            }
            else
            {
                appWindow.ResizeClient(new SizeInt32(taskbarRect.right - taskbarRect.left, WidgetHostHeight));
            }

            Log.Debug("Taskbar rect: {@rect}", taskbarRect);
        }

        private void TaskbarWatcher_TaskbarChangedNotificationStarted(object sender, TaskbarChangedEventArgs e)
        {
            if (!initialized || destroyed || e.IsTaskbarHidden && e.Reason is not (TaskbarChangeReason.Size or TaskbarChangeReason.Location))
            {
                e.Canceled = true;
                return;
            }

            if (e.Reason == TaskbarChangeReason.Location)
            {
                isTaskbarHorizontal = e.IsTaskbarHorizontal;
                widgetSummary.DispatcherQueue.TryEnqueue(
                    () =>
                    widgetSummary.Orientation = isTaskbarHorizontal ?
                    Microsoft.UI.Xaml.Controls.Orientation.Horizontal :
                    Microsoft.UI.Xaml.Controls.Orientation.Vertical);
            }

            if (isTaskbarHorizontal)
            {
                int savedOffsetX = Properties.Settings.Default.CustomPosition;

                // -1 means the user didn't set manual position
                if (savedOffsetX == -1 && e.Reason == TaskbarChangeReason.Alignment)
                {
                    Log.Debug("Triggering an animation (hide) due to taskbar alignment change");
                    // This only to make the widget show an animation :)
                    widgetSummary.DispatcherQueue.TryEnqueue(() => (host.Content as GridEx).Children.Clear());
                }
                else if (savedOffsetX > -1 && e.Reason != TaskbarChangeReason.TabletMode)
                {
                    e.Canceled = true;
                }
            }
            else
            {
                int savedOffsetY = Properties.Settings.Default.CustomPositionY;

                // -1 means the user didn't set manual position
                if (savedOffsetY == -1 && e.Reason == TaskbarChangeReason.Alignment)
                {
                    Log.Debug("Triggering an animation (hide) due to taskbar alignment change");
                    // This only to make the widget show an animation :)
                    widgetSummary.DispatcherQueue.TryEnqueue(() => (host.Content as GridEx).Children.Clear());
                }
                else if (savedOffsetY > -1 && e.Reason != TaskbarChangeReason.TabletMode)
                {
                    e.Canceled = true;
                }
            }
        }

        private void TaskbarWatcher_TaskbarChangedNotificationCompleted(object sender, TaskbarChangedEventArgs e)
        {
            if (initialized && !destroyed)
            {
                if (e.Reason is TaskbarChangeReason.Size or TaskbarChangeReason.Location)
                {
                    // resizing will trigger position update
                    ResizeHost();
                }
                else
                {
                    if (e.IsTaskbarHorizontal)
                    {
                        UpdateHorizontalPosition(e.Reason, e.IsTaskbarCentered, e.IsTaskbarWidgetsEnabled);
                    }
                    else
                    {
                        UpdateVerticalPosition(e.Reason, e.IsTaskbarCentered, e.IsTaskbarWidgetsEnabled);
                    }
                }
            }
        }

        private void InjectIntoTaskbar()
        {
            Log.Information("Attempting to inject widget into taskbar");
            int attempts = 0;

            while (attempts++ <= 3)
            {
                Log.Debug($"Attempt #{attempts} to inject the widget");
                var result = User32.SetParent(hwnd, hwndShell);

                if (result != IntPtr.Zero)
                {
                    Log.Information("Widget injected successfully");
                    return;
                }

                System.Threading.Thread.Sleep(1000);
            }

            Dispose();
            
            throw new WidgetNotInjectedException("Could not inject the widget into the taskbar.\nThe taskbar may be in use.");
        }

        private void WidgetSummary_DisplayModeChanged(DisplayMode displayMode)
        {
            Log.Information($"Display mode changed: {displayMode}");

            if (isTaskbarHorizontal)
            {
                int width = DefaultWidgetHostWidth;

                if (displayMode is DisplayMode.Compact or DisplayMode.CompactNoCountdown)
                {
                    width = CompactWidgetHostWidth;
                }
                else if (displayMode == DisplayMode.CompactHorizontalFull)
                {
                    width = CompactFullWidgetHostWidth;
                }

                width = (int)Math.Ceiling(dpiScale * width);

                if (width != WidgetHostWidth)
                {
                    WidgetHostWidth = width;

                    Log.Debug($"Resizing widget host to new width: {width}");
                    appWindow.ResizeClient(new SizeInt32(WidgetHostWidth, appWindow.Size.Height));

                    UpdatePosition();
                }
            }
            else
            {
                int height = DefaultWidgetHostHeight;

                if (displayMode is DisplayMode.Compact or DisplayMode.CompactNoCountdown)
                {
                    height = CompactWidgetHostHeight;
                }

                height = (int)Math.Ceiling(dpiScale * height);

                if (height != WidgetHostHeight)
                {
                    WidgetHostHeight = height;

                    Log.Debug($"Resizing widget host to new height: {height}");
                    appWindow.ResizeClient(new SizeInt32(appWindow.Size.Width, WidgetHostHeight));

                    UpdatePosition();
                }
            }
        }

        private void AppWindow_Destroying(AppWindow sender, object args)
        {
            Log.Information("Widget host is being destroyed");
            appWindow.Destroying -= AppWindow_Destroying;
            widgetSummary?.Detach();
            Destroying?.Invoke(this, EventArgs.Empty);
            destroyed = true;
        }

        public void Show()
        {
            Log.Debug("Showing widget host's appwindow");
            appWindow.Show(false);
        }

        public void Destroy()
        {
            Log.Debug("Destroying widget host's appwindow");
            appWindow.Destroy();
        }

        public void UpdatePosition(bool force = false, TaskbarChangeReason reason = TaskbarChangeReason.None)
        {
            if (force &&
                (isTaskbarHorizontal && Properties.Settings.Default.CustomPosition != -1 ||
                (!isTaskbarHorizontal && Properties.Settings.Default.CustomPositionY != -1)))
            {
                Log.Information("Resetting widget position to auto mode");

                if (isTaskbarHorizontal)
                {
                    Properties.Settings.Default.CustomPosition = -1;
                }
                else
                {
                    Properties.Settings.Default.CustomPositionY = -1;
                }

                if (Properties.Settings.Default.IsConfigured)
                {
                    Properties.Settings.Default.Save();
                }
            }

            Task.Run(() => UpdatePositionImpl(reason));
        }

        private void UpdatePositionImpl(TaskbarChangeReason changeReason)
        {
            bool isCentered = SystemInfos.IsTaskBarCentered();
            bool isWidgetsEnabled = SystemInfos.IsTaskBarWidgetsEnabled();

            if (isTaskbarHorizontal)
            {
                UpdateHorizontalPosition(changeReason, isCentered, isWidgetsEnabled);
            }
            else
            {
                UpdateVerticalPosition(changeReason, isCentered, isWidgetsEnabled);
            }
        }

        private async Task UpdateHorizontalPosition(TaskbarChangeReason changeReason, bool isCentered, bool isWidgetsEnabled)
        {
            Log.Information($"Updating widget's horizontal position. Reason={changeReason}, Taskbar centered={isCentered}, Widgets enabled={isWidgetsEnabled}");
            int offsetX = Properties.Settings.Default.CustomPosition;

            RECT taskbarRect = GetTaskbarRect();

            // -1 means the user didn't set manual position, so we have to find the best one
            if (offsetX == -1)
            {
                Log.Debug("Updating position in auto mode");
                var widgetsButton = isWidgetsEnabled ? await taskbarWatcher.GetAutomationElementAsync(WidgetsButtonAutomationId) : null;
                var widgetsButtonRect = widgetsButton?.CurrentBoundingRectangle;

                // convert to local coords
                if (widgetsButtonRect.HasValue)
                {
                    var displayPosition = Display.CachedSettings.Position;
                    var wbRect = widgetsButtonRect.Value;
                    wbRect.left -= displayPosition.X;
                    wbRect.right -= displayPosition.X;
                    wbRect.top -= displayPosition.Y;
                    wbRect.bottom -= displayPosition.Y;
                    widgetsButtonRect = wbRect;
                }

                RECT trayNotifyRect = await GetTrayAreaRectAsync();

                Log.Debug("Widgets button rect: {@widgetsButtonRect}", widgetsButtonRect);

                if (isCentered)
                {
                    if (IsRtlUI)
                    {
                        offsetX = (widgetsButtonRect?.left ?? taskbarRect.right) - WidgetHostWidth;
                    }
                    else
                    {
                        offsetX = widgetsButtonRect?.right ?? 0;
                    }
                }
                else
                {
                    if (IsRtlUI)
                    {
                        if (widgetsButton is not null && (widgetsButtonRect.Value.left - trayNotifyRect.right) < WidgetHostWidth)
                        {
                            offsetX = widgetsButtonRect.Value.right;
                        }
                        else
                        {
                            offsetX = trayNotifyRect.right;
                        }
                    }
                    else
                    {
                        if (widgetsButton is not null && (trayNotifyRect.left - widgetsButtonRect.Value.right) < WidgetHostWidth)
                        {
                            offsetX = widgetsButtonRect.Value.left - WidgetHostWidth;
                        }
                        else
                        {
                            offsetX = trayNotifyRect.left - WidgetHostWidth;
                        }
                    }
                }

                Log.Debug($"Estimated OffsetX based on alignment: {offsetX}");

                try
                {
                    Log.Debug("Looking for other injected widgets");
                    List<IntPtr> wnds = GetOtherInjectedWindows();
                    Log.Debug($"Count of other injected widgets: {wnds.Count}");

                    foreach (var wnd in wnds)
                    {
                        User32.GetWindowRect(wnd, out var bounds);

                        if (bounds.right < offsetX || bounds.left > (offsetX + WidgetHostWidth))
                        {
                            continue;
                        }

                        Log.Debug("Found an overlapping injected widget: {@bounds}", bounds);

                        if (isCentered == IsRtlUI)
                        {
                            offsetX = bounds.left - WidgetHostWidth;
                        }
                        else
                        {
                            offsetX = bounds.right;
                        }
                    }

                    Log.Debug($"Estimated OffsetX after looking for other injected widgets: {offsetX}");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"Error occured while looking for other injected widgets: {ex.Message}");
#if DEBUG
                    throw;
#endif
                }

                if (IsRtlUI)
                {
                    offsetX = Math.Clamp(offsetX, trayNotifyRect.right, taskbarRect.right - WidgetHostWidth);
                }
                else
                {
                    offsetX = Math.Clamp(offsetX, 0, trayNotifyRect.left - WidgetHostWidth);
                }

                Log.Debug($"Final OffsetX: {offsetX} (previous={currentOffsetX})");
            }

            User32.GetWindowRect(hwndReBar, out RECT barRect);
            // taskbarRect is in local coords (relative to the display) while barRect is in screen coords
            int offsetY = barRect.top - Display.CachedSettings.Position.Y - taskbarRect.top;
            Log.Debug($"Final OffsetY: {offsetY} (previous={currentOffsetY})");

            if (currentOffsetY != offsetY)
            {
                appWindow.MoveAndResize(new RectInt32(offsetX, offsetY, WidgetHostWidth, barRect.bottom - barRect.top));
                currentOffsetX = offsetX;
                currentOffsetY = offsetY;
            }
            else if (currentOffsetX != offsetX)
            {
                appWindow.Move(new PointInt32(offsetX, offsetY));
                currentOffsetX = offsetX;
            }

            widgetSummary.DispatcherQueue.TryEnqueue(() =>
            {
                InvalidateElementsAlignment(Properties.Settings.Default.AutoAlignment);

                // This only to make the widget show an animation :)
                var grid = host.Content as GridEx;

                if (changeReason == TaskbarChangeReason.Alignment || grid.Children.Count == 0)
                {
                    Log.Debug("Triggering an animation (show) due to taskbar alignment change");
                    grid.Children.Add(widgetSummary);
                }
            });
        }

        private async Task UpdateVerticalPosition(TaskbarChangeReason changeReason, bool isCentered, bool isWidgetsEnabled)
        {
            Log.Information($"Updating widget's vertical position. Reason={changeReason}, Taskbar centered={isCentered}, Widgets enabled={isWidgetsEnabled}");
            int offsetY = Properties.Settings.Default.CustomPositionY;
            currentOffsetX = 0;

            RECT taskbarRect = GetTaskbarRect();

            // -1 means the user didn't set manual position, so we have to find the best one
            if (offsetY == -1)
            {
                Log.Debug("Updating position in auto mode");
                var widgetsButton = isWidgetsEnabled ? await taskbarWatcher.GetAutomationElementAsync(WidgetsButtonAutomationId) : null;
                var widgetsButtonRect = widgetsButton?.CurrentBoundingRectangle;

                // convert to local coords
                if (widgetsButtonRect.HasValue)
                {
                    var displayPosition = Display.CachedSettings.Position;
                    var wbRect = widgetsButtonRect.Value;
                    wbRect.left -= displayPosition.X;
                    wbRect.right -= displayPosition.X;
                    wbRect.top -= displayPosition.Y;
                    wbRect.bottom -= displayPosition.Y;
                    widgetsButtonRect = wbRect;
                }

                RECT trayNotifyRect = await GetTrayAreaRectAsync();

                Log.Debug("Widgets button rect: {@widgetsButtonRect}", widgetsButtonRect);

                if (isCentered)
                {
                    offsetY = widgetsButtonRect?.bottom ?? 0;
                }
                else
                {
                    if (widgetsButton is not null && (trayNotifyRect.top - widgetsButtonRect.Value.bottom) < WidgetHostHeight)
                    {
                        offsetY = widgetsButtonRect.Value.top - WidgetHostHeight;
                    }
                    else
                    {
                        offsetY = trayNotifyRect.top - WidgetHostHeight;
                    }
                }

                Log.Debug($"Estimated OffsetY based on alignment: {offsetY}");

                try
                {
                    Log.Debug("Looking for other injected widgets");
                    List<IntPtr> wnds = GetOtherInjectedWindows();
                    Log.Debug($"Count of other injected widgets: {wnds.Count}");

                    foreach (var wnd in wnds)
                    {
                        User32.GetWindowRect(wnd, out var bounds);

                        if (bounds.bottom < offsetY || bounds.top > (offsetY + WidgetHostHeight))
                        {
                            continue;
                        }

                        Log.Debug("Found an overlapping injected widget: {@bounds}", bounds);

                        offsetY = bounds.bottom;
                    }

                    Log.Debug($"Estimated OffsetY after looking for other injected widgets: {offsetY}");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"Error occured while looking for other injected widgets: {ex.Message}");
#if DEBUG
                    throw;
#endif
                }

                offsetY = Math.Clamp(offsetY, 0, trayNotifyRect.top - WidgetHostHeight);

                Log.Debug($"Final OffsetY: {offsetY} (previous={currentOffsetY})");
            }

            User32.GetWindowRect(hwndReBar, out RECT barRect);
            // taskbarRect is in local coords (relative to the display) while barRect is in screen coords
            //int offsetY = barRect.top - Display.CachedSettings.Position.Y - taskbarRect.top;
            Log.Debug($"Final OffsetY: {offsetY} (previous={currentOffsetY})");

            if (currentOffsetY != offsetY)
            {
                appWindow.Move(new PointInt32(currentOffsetX, offsetY));
                currentOffsetY = offsetY;
            }

            widgetSummary.DispatcherQueue.TryEnqueue(() =>
            {
                // This only to make the widget show an animation :)
                var grid = host.Content as GridEx;

                if (changeReason == TaskbarChangeReason.Alignment || grid.Children.Count == 0)
                {
                    Log.Debug("Triggering an animation (show) due to taskbar alignment change");
                    grid.Children.Add(widgetSummary);
                }
            });
        }

        private RECT GetTaskbarRect()
        {
            User32.GetWindowRect(hwndShell, out RECT taskbarRect);
            Log.Debug("Current taskbar rect: {@rect}", taskbarRect);

            // convert to local coords
            var displaySettings = Display.CachedSettings;
            taskbarRect.left -= displaySettings.Position.X;
            taskbarRect.right -= displaySettings.Position.X;
            taskbarRect.top -= displaySettings.Position.Y;
            taskbarRect.bottom -= displaySettings.Position.Y;

            return taskbarRect;
        }

        private async Task<RECT> GetTrayAreaRectAsync()
        {
            User32.GetWindowRect(hwndTrayNotify, out RECT trayNotifyRect);

            var displayPosX = Display.CachedSettings.Position.X;
            var displayPosY = Display.CachedSettings.Position.Y;

            // In secondary displays there is no tray area, so we set the values of system clock
            if (hwndTrayNotify == IntPtr.Zero)
            {
                Log.Debug("There is no system tray area, use clock element instead");
                var clockElement = await taskbarWatcher.GetAutomationElementByClassNameAsync(SecondaryClockClassName);

                if (clockElement is null && SystemInfos.IsWindows11_OrLater)
                {
                    Log.Debug("Couldn't find clock element, trying the alternative class name...");
                    clockElement = await taskbarWatcher.GetAutomationElementByClassNameAsync(SecondaryClockClassNameAlt);
                }

                if (clockElement is null)
                {
                    // fallback to the edge of the taskbar
                    Log.Debug("Couldn't find clock element, fallback to the edge of the taskbar");
                    User32.GetWindowRect(hwndShell, out RECT taskbarRect);
                    trayNotifyRect = new RECT
                    {
                        left = (IsRtlUI ? taskbarRect.left : taskbarRect.right) - displayPosX,
                        right = (IsRtlUI ? taskbarRect.right : taskbarRect.left) - displayPosX,
                        top = taskbarRect.bottom - displayPosY
                    };
                }
                else
                {
                    if (IsRtlUI)
                    {
                        trayNotifyRect.right = clockElement.CurrentBoundingRectangle.right - displayPosX;
                    }
                    else
                    {
                        trayNotifyRect.left = clockElement.CurrentBoundingRectangle.left - displayPosX;
                    }

                    trayNotifyRect.top = clockElement.CurrentBoundingRectangle.top - displayPosY; 
                }
            }
            
            Log.Debug("System tray rect: {@trayRect}", trayNotifyRect);

            return trayNotifyRect;
        }

        public void StartDragging()
        {
            if (!isDragging)
            {
                Log.Information("Start dragging widget");
                widgetSummary.IsHitTestVisible = false;
                User32.SetCursorPos(appWindow.Position.X + appWindow.Size.Width / 2, appWindow.Position.Y + appWindow.Size.Height / 2);
                host.Content.KeyUp += Content_KeyUp;
                host.Content.PointerPressed += Content_PointerPressed;
                host.Content.PointerReleased += Content_PointerReleased;
                isDragging = true;
                (host.Content as GridEx).SetCursor(
                    isTaskbarHorizontal ?
                    Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast :
                    Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth);

                // If the command is triggered from tray menu then we need to make the window focused to receive keyboard events
                if (!host.HasFocus && hwnd != User32.GetForegroundWindow())
                {
                    User32.SetForegroundWindow(hwnd);
                }
            }
        }

        public void EndDragging(bool revert)
        {
            if (isDragging)
            {
                Log.Information("End dragging widget");
                isDragging = false;
                host.Content.ReleasePointerCaptures();
                host.Content.KeyUp -= Content_KeyUp;
                host.Content.PointerMoved -= Content_PointerMoved;
                host.Content.PointerPressed -= Content_PointerPressed;
                host.Content.PointerReleased -= Content_PointerReleased;
                (host.Content as GridEx).ResetCursor();
                widgetSummary.IsHitTestVisible = true;
                
                if (revert)
                {
                    appWindow.Move(new PointInt32(currentOffsetX, currentOffsetY));
                }
                else
                {
                    if (isTaskbarHorizontal)
                    {
                        int newX = appWindow.Position.X - Display.CachedSettings.Position.X;
                        Log.Information($"New X offset={newX}; Old position={currentOffsetX}");
                        currentOffsetX = newX;
                        Properties.Settings.Default.CustomPosition = currentOffsetX;
                    }
                    else
                    {
                        int newY = appWindow.Position.Y - Display.CachedSettings.Position.Y;
                        Log.Information($"New Y offset={newY}; Old position={currentOffsetY}");
                        currentOffsetY = newY;
                        Properties.Settings.Default.CustomPositionY = currentOffsetY;
                    }

                    if (Properties.Settings.Default.IsConfigured)
                    {
                        Properties.Settings.Default.Save();
                    }

                    ManualPositionChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private void Content_KeyUp(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Escape && isDragging)
            {
                Log.Information("Pressed on Esc key while dragging widget");
                EndDragging(true);
            }
        }

        private void Content_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            EndDragging(false);
        }

        private void Content_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            e.Handled = true;
            host.Content.PointerMoved += Content_PointerMoved;
            host.Content.CapturePointer(e.Pointer);
            User32.GetCursorPos(out var lpPoint);
            // The order is VERY IMPORTANT!
            draggingInnerOffsetX = lpPoint.x - appWindow.Position.X;
            lpPoint.x -= Display.CachedSettings.Position.X;
            lastCursorPositionX = lpPoint.x;
            // The order is VERY IMPORTANT!
            draggingInnerOffsetY = lpPoint.y - appWindow.Position.Y;
            lpPoint.y -= Display.CachedSettings.Position.Y;
            lastCursorPositionY = lpPoint.y;
        }

        private async void Content_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            RECT taskbarRect = GetTaskbarRect();
            RECT trayNotifyRect = await GetTrayAreaRectAsync();

            if (!isDragging)
            {
                return;
            }

            if (isTaskbarHorizontal)
            {
                var displayPosX = Display.CachedSettings.Position.X;
                User32.GetCursorPos(out var lpPoint);
                lpPoint.x -= displayPosX;

                int minCursorX, maxCursorX;

                if (IsRtlUI)
                {
                    minCursorX = trayNotifyRect.right + draggingInnerOffsetX;
                    maxCursorX = taskbarRect.right - WidgetHostWidth + draggingInnerOffsetX;
                }
                else
                {
                    minCursorX = draggingInnerOffsetX;
                    maxCursorX = trayNotifyRect.left - WidgetHostWidth + draggingInnerOffsetX;
                }

                lpPoint.x = Math.Clamp(lpPoint.x, minCursorX, maxCursorX);

                int delta = lpPoint.x - lastCursorPositionX;
                int newX = delta + appWindow.Position.X - displayPosX;

                appWindow.Move(new PointInt32(newX, currentOffsetY));
                lastCursorPositionX = lpPoint.x;
                InvalidateElementsAlignment(Properties.Settings.Default.AutoAlignment);
            }
            else
            {
                var displayPosY = Display.CachedSettings.Position.Y;
                User32.GetCursorPos(out var lpPoint);
                lpPoint.y -= displayPosY;

                int minCursorY, maxCursorY;

                minCursorY = draggingInnerOffsetY;
                maxCursorY = trayNotifyRect.top - WidgetHostHeight + draggingInnerOffsetY;

                lpPoint.y = Math.Clamp(lpPoint.y, minCursorY, maxCursorY);

                int delta = lpPoint.y - lastCursorPositionY;
                int newY = delta + appWindow.Position.Y - displayPosY;

                appWindow.Move(new PointInt32(currentOffsetX, newY));
                lastCursorPositionY = lpPoint.y;
            }

            // This is necessary to make sure the content can raise keyboard events
            host.Content.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
        }

        public void InvalidateElementsAlignment(bool autoAlign)
        {
            if (autoAlign && isTaskbarHorizontal)
            {
                User32.GetWindowRect(hwndShell, out RECT taskbarRect);
                int taskbarWidth = taskbarRect.right - taskbarRect.left;
                int widgetMiddleX = appWindow.Position.X + appWindow.Size.Width / 2 - Display.CachedSettings.Position.X;
                float resolution = 0.15f;
                bool condition = IsRtlUI ? widgetMiddleX >= taskbarWidth * (1 - resolution) : widgetMiddleX <= taskbarWidth * resolution;

                if (condition && IsRtlUI == LocaleManager.Default.CurrentCulture.TextInfo.IsRightToLeft)
                {
                    widgetSummary.ElementsAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left;
                    return;
                }
            }

            widgetSummary.ElementsAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center;
        }

        private void RegisterWindowClass()
        {
            wndProc = new WndProc(WindowProc);
            var wndClass = new WNDCLASSEX();
            wndClass.cbSize = (uint)Marshal.SizeOf(wndClass);
            wndClass.hInstance = Kernel32.GetModuleHandle(null);
            wndClass.lpfnWndProc = wndProc;
            wndClass.lpszClassName = WidgetClassName;

            User32.RegisterClassEx(ref wndClass);
        }

        private IntPtr CreateHostWindow(IntPtr parent)
        {
            RegisterWindowClass();

            var displayPosition = Display.CachedSettings.Position;

            var hwnd = User32.CreateWindowEx(
                dwExStyle: WindowStylesExtended.WS_EX_LAYERED,
                lpClassName: WidgetClassName,
                lpWindowName: "WidgetHost",
                dwStyle: WindowStyles.WS_POPUP,
                x: displayPosition.X, y: displayPosition.Y,
                nWidth: 0, nHeight: 0,
                hWndParent: parent,
                hMenu: IntPtr.Zero,
                hInstance: IntPtr.Zero,
                lpParam: IntPtr.Zero);

            return hwnd;
        }

        // https://stackoverflow.com/a/28055461/4644774
        private List<IntPtr> GetOtherInjectedWindows()
        {
            List<IntPtr> childHandles = new List<IntPtr>();

            GCHandle gcChildhandlesList = GCHandle.Alloc(childHandles);
            IntPtr pointerChildHandlesList = GCHandle.ToIntPtr(gcChildhandlesList);

            try
            {
                EnumWindowProc childProc = new EnumWindowProc(EnumWindow);
                User32.EnumChildWindows(hwndShell, childProc, pointerChildHandlesList);
            }
            finally
            {
                gcChildhandlesList.Free();
            }

            return childHandles;
        }

        private bool EnumWindow(IntPtr hWnd, IntPtr lParam)
        {
            if (hWnd != this.hwnd && User32.GetAncestor(hWnd, GetAncestorFlags.GA_PARENT) == hwndShell)
            {
                StringBuilder builder = new StringBuilder(256);
                User32.GetClassName(hWnd, builder, builder.MaxCapacity);
                string className = builder.ToString();

                if (!IsSystemWindow(className) && className != "#32770")
                {
                    GCHandle gcChildhandlesList = GCHandle.FromIntPtr(lParam);
                    List<IntPtr> childHandles = gcChildhandlesList.Target as List<IntPtr>;
                    childHandles.Add(hWnd);
                }
            }

            return true;

            static bool IsSystemWindow(string className)
            {
                return className
                    // Common
                    is "Start"
                    or "TrayDummySearchControl"
                    or "ReBarWindow32"
                    or "TrayNotifyWnd"
                    or "WorkerW"
                    // Windows 10 only
                    or "TrayButton"
                    or "DynamicContent2"
                    // Windows 11 only
                    or "Windows.UI.Core.CoreWindow"
                    or "Windows.UI.Composition.DesktopWindowContentBridge";
            }
        }

        private IntPtr WindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
        {
            var msg = (WindowMessage)uMsg;

            if (msg == WindowMessage.WM_SETTINGCHANGE && lParam != IntPtr.Zero)
            {
                string area = Marshal.PtrToStringAnsi(lParam);

                if (area is "UserInteractionMode" or "ConvertibleSlateMode")
                {
                    Log.Information($"Detected Windows settings change: {area}");
                    UpdatePosition(reason: TaskbarChangeReason.TabletMode);
                }
            }

            return User32.DefWindowProc(hWnd, uMsg, wParam, lParam);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    Log.Information("Disposing widget host");

                    // TODO: dispose managed state (managed objects)

                    if (!destroyed)
                    {
                        appWindow?.Destroy();
                    }

                    if (widgetSummary is not null)
                    {
                        widgetSummary.Detach();
                        widgetSummary.DisplayModeChanged -= WidgetSummary_DisplayModeChanged;
                    }

                    taskbarWatcher.TaskbarChangedNotificationStarted -= TaskbarWatcher_TaskbarChangedNotificationStarted;
                    taskbarWatcher.TaskbarChangedNotificationCompleted -= TaskbarWatcher_TaskbarChangedNotificationCompleted;
                    taskbarWatcher.Dispose();
                    host.Dispose();
                }

                // TODO: free unmanaged resources (unmanaged objects) and override finalizer
                // TODO: set large fields to null
                User32.UnregisterClass(WidgetClassName, Kernel32.GetModuleHandle(null));
                disposedValue = true;
            }
        }

        // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
        ~TaskBarWidget()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: false);
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
