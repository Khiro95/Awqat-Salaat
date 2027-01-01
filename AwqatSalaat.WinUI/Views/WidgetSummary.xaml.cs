using AwqatSalaat.Extensions;
using AwqatSalaat.Helpers;
using AwqatSalaat.ViewModels;
using AwqatSalaat.WinUI.Helpers;
using AwqatSalaat.WinUI.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Serilog;
using System;
using System.Linq;
using Windows.Foundation;
#if PACKAGED
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
#endif

namespace AwqatSalaat.WinUI.Views
{
    public sealed partial class WidgetSummary : UserControl
    {
        private const string NearNotificationTag = "NearNotification";
        private const string AdhanSoundTag = "Adhan";

#if DEBUG
        public static WidgetSummary Current { get; private set; }
#endif

        public static readonly DependencyProperty ElementsAlignmentProperty = DependencyProperty.Register(
            "ElementsAlignment",
            typeof(HorizontalAlignment),
            typeof(WidgetSummary),
            new PropertyMetadata(HorizontalAlignment.Center));

        public HorizontalAlignment ElementsAlignment
        {
            get => (HorizontalAlignment)GetValue(ElementsAlignmentProperty);
            set => SetValue(ElementsAlignmentProperty, value);
        }

        public static DependencyProperty OrientationProperty = DependencyProperty.Register(
            nameof(Orientation),
            typeof(Orientation),
            typeof(WidgetSummary),
            new PropertyMetadata(Orientation.Horizontal, propertyChangedCallback: OnOrientationChanged));

        private static void OnOrientationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var widget = (WidgetSummary)d;
            widget.InvalidateOrientation();
        }

        public Orientation Orientation
        {
            get => (Orientation)GetValue(OrientationProperty);
            set => SetValue(OrientationProperty, value);
        }

        private bool shouldBeCompactHorizontally;
        private DisplayMode currentDisplayMode = DisplayMode.Default;
        private AudioPlayerSession currentAudioSession;
#if PACKAGED
        private DispatcherTimer lockScreenTimer;
#endif

        // When the widget is shown on many displays, only the main instance plays sounds and sends toast notifications
        private readonly bool isMain;
        private bool subscribed;

        private static int instancesCount;

        // The group of RadioMenuFlyoutItem is shared by the whole app, so each instance needs its own group,
        // otherwise checking an item in one instance unchecks the same item in the others
        private readonly string displayGroupName = "DisplayGroup_" + System.Threading.Interlocked.Increment(ref instancesCount);

        // The view model is shared between all the instances, so they all show the same data
        // and settings changes made through one instance are reflected in the others.
        private WidgetViewModel ViewModel => WidgetViewModel.Instance;

        public event Action<DisplayMode> DisplayModeChanged;

        public WidgetSummary() : this(true)
        {
        }

        public WidgetSummary(bool isMain)
        {
            this.isMain = isMain;
            this.DataContext = ViewModel;
            this.InitializeComponent();
            this.Orientation = SystemInfos.IsTaskBarHorizontal() ? Orientation.Horizontal : Orientation.Vertical;

            foreach (var item in displayFlyoutSubItem.Items.OfType<RadioMenuFlyoutItem>())
            {
                item.GroupName = displayGroupName;
            }
#if DEBUG
            Current = this;
            Properties.Settings.Default.IsConfigured = false;
#endif
            this.Loaded += WidgetSummary_Loaded;
            this.Unloaded += WidgetSummary_Unloaded;
            SubscribeToEvents();

            UpdateDirection();
            UpdateNotificationSound();
            InvalidateOrientation();
            InvalidateToggleButtonThemeDictionaries();
        }

        // The view model outlives this control, so the subscriptions must be released explicitly when the widget is destroyed
        public void Detach()
        {
            UnsubscribeFromEvents();
            currentAudioSession?.End();
        }

        private void SubscribeToEvents()
        {
            if (subscribed)
            {
                return;
            }

            subscribed = true;
            ViewModel.WidgetSettings.Updated += WidgetSettings_Updated;
            ViewModel.WidgetSettings.Realtime.PropertyChanged += Settings_PropertyChanged;
            LocaleManager.Default.CurrentChanged += LocaleManager_CurrentChanged;
            ThemeHelper.ThemeChanged += ThemeHelper_ThemeChanged;
            DisplayHelper.DisplayChanged += DisplayHelper_DisplayChanged;

            if (isMain)
            {
                ViewModel.NearNotificationStarted += ViewModel_NearNotificationStarted;
                ViewModel.NearNotificationStopped += ViewModel_NearNotificationStopped;
                ViewModel.PrayerTimeEntered += ViewModel_PrayerTimeEntered;
                Notification.NotificationManager.ShowWidgetRequested += NotificationManager_ShowWidgetRequested;
                Notification.NotificationManager.DismissReminderRequested += NotificationManager_DismissReminderRequested;
                Notification.NotificationManager.StopReminderSoundRequested += NotificationManager_StopReminderSoundRequested;
                Notification.NotificationManager.StopAdhanRequested += NotificationManager_StopAdhanRequested;
            }
        }

        private void UnsubscribeFromEvents()
        {
            if (!subscribed)
            {
                return;
            }

            subscribed = false;
            ViewModel.WidgetSettings.Realtime.PropertyChanged -= Settings_PropertyChanged;
            ViewModel.WidgetSettings.Updated -= WidgetSettings_Updated;
            ViewModel.NearNotificationStarted -= ViewModel_NearNotificationStarted;
            ViewModel.NearNotificationStopped -= ViewModel_NearNotificationStopped;
            ViewModel.PrayerTimeEntered -= ViewModel_PrayerTimeEntered;
            LocaleManager.Default.CurrentChanged -= LocaleManager_CurrentChanged;
            ThemeHelper.ThemeChanged -= ThemeHelper_ThemeChanged;
            Notification.NotificationManager.ShowWidgetRequested -= NotificationManager_ShowWidgetRequested;
            Notification.NotificationManager.DismissReminderRequested -= NotificationManager_DismissReminderRequested;
            Notification.NotificationManager.StopReminderSoundRequested -= NotificationManager_StopReminderSoundRequested;
            Notification.NotificationManager.StopAdhanRequested -= NotificationManager_StopAdhanRequested;
            DisplayHelper.DisplayChanged -= DisplayHelper_DisplayChanged;
        }

        private void DisplayHelper_DisplayChanged(object sender, DisplayChangedEventArgs e)
        {
            if (e.Reason
                is DisplayChangedReason.Connected
                or DisplayChangedReason.Disconnected
                or DisplayChangedReason.PrimaryDisplay
                or DisplayChangedReason.PrimaryDuplicated
                or DisplayChangedReason.PrimaryDeduplicated)
            {
                DispatcherQueue.TryEnqueue(UpdateDisplayMenu);
            }
        }

        private void NotificationManager_StopAdhanRequested()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (currentAudioSession?.Tag == AdhanSoundTag)
                {
                    Log.Information("Stopping adhan sound after interacting with toast notification");
                    currentAudioSession.End();
                }
            });
        }

        private void NotificationManager_StopReminderSoundRequested()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (currentAudioSession?.Tag == NearNotificationTag)
                {
                    Log.Information("Stopping reminder sound after interacting with toast notification");
                    currentAudioSession.End();
                }
            });
        }

        private void NotificationManager_DismissReminderRequested()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                Log.Information("Dismissing reminder after interacting with toast notification");
                ViewModel.DisplayedTime.DismissNotification.Execute(null);
            });
        }

        private void NotificationManager_ShowWidgetRequested()
        {
            Log.Information("Showing widget's panel after clicking on toast notification");
            //DispatcherQueue.TryEnqueue(() => ToggleButton_Checked(toggle, null));
            DispatcherQueue.TryEnqueue(() => toggle.IsChecked = true);
        }

        private void ThemeHelper_ThemeChanged()
        {
            DispatcherQueue.TryEnqueue(UpdateTheme);
        }

        private void UpdateTheme()
        {
            this.RequestedTheme = ThemeHelper.ButtonTheme;
            Log.Information($"Updated theme: {this.RequestedTheme}");
        }

        private void ReloadThemes()
        {
            ThemeHelper.ReloadElementTheme(this, this.RequestedTheme);

            var flyoutPresenter = flyout.GetPresenter();

            if (flyoutPresenter?.RequestedTheme is ElementTheme currentTheme)
            {
                ThemeHelper.ReloadElementTheme(flyoutPresenter, currentTheme);
            }
        }
        
        private void WidgetSummary_Loaded(object sender, RoutedEventArgs e)
        {
            Log.Information("Widget summary loaded");
            // The control can be unloaded then loaded again (e.g. when the taskbar alignment changes)
            SubscribeToEvents();
            UpdateTheme();
            UpdateDisplayMode();
            UpdateDisplayMenu();
#if PACKAGED
            if (isMain)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, InvalidateLockScreenTimer);
            }
#endif
        }

        private void WidgetSummary_Unloaded(object sender, RoutedEventArgs e)
        {
            Log.Information("Widget summary unloaded");
            UnsubscribeFromEvents();

            currentAudioSession?.End();

#if PACKAGED
            try
            {
                DestroyLockScreenTimer();
            }
            catch (Exception ex)
            {
                Log.Warning($"An error occured while destroying lock screen timer in Unloaded handler: {ex?.Message}");
            }
#endif
        }

        private void Settings_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName
                is nameof(Properties.Settings.ShowCountdown)
                or nameof(Properties.Settings.UseCompactMode)
                or nameof(Properties.Settings.IsCompactHorizontalFull))
            {
                flyout?.DisableLightDismissTemporarily();
                UpdateDisplayMode();
            }
            else if (e.PropertyName is nameof(Properties.Settings.AutoAlignment) or nameof(Properties.Settings.DisplayLanguage))
            {
                TaskBarManager.InvalidateWidgetElementsAlignment(ViewModel.WidgetSettings.Realtime.AutoAlignment);
            }
            else if (e.PropertyName ==  nameof(Properties.Settings.ThemeAccent))
            {
                ReloadThemes();
            }
            else if (e.PropertyName == nameof(Properties.Settings.ShortTimePattern))
            {
                Bindings.Update();
            }
            else if (e.PropertyName == nameof(Properties.Settings.TaskbarButtonBackgroundType))
            {
                InvalidateToggleButtonThemeDictionaries();
            }
        }

        private void InvalidateToggleButtonThemeDictionaries()
        {
            // When the user selects a custom background for the taskbar button,
            // the ToggleButton's background of Checked state is hidden
            // to make the pure background visible.
            if (ViewModel.WidgetSettings.Realtime.TaskbarButtonBackgroundType != Configurations.WidgetButtonBackgroundType.None)
            {
                var dictionary = this.Resources["OverridesForCustomToggleBackground"] as ResourceDictionary;

                foreach (var kv in dictionary.ThemeDictionaries)
                {
                    if (toggle.Resources.ThemeDictionaries.ContainsKey(kv.Key))
                    {
                        var thDict = (ResourceDictionary)toggle.Resources.ThemeDictionaries[kv.Key];

                        foreach (var item in (ResourceDictionary)kv.Value)
                        {
                            thDict[item.Key] = item.Value;
                        }
                    }
                }

                // Reload the theme to apply the changes
                ThemeHelper.ReloadElementTheme(this, this.RequestedTheme);
            }
            else
            {
                foreach (var kv in toggle.Resources.ThemeDictionaries)
                {
                    (kv.Value as ResourceDictionary)?.Clear();
                }

                // Reload the theme to apply the changes
                ThemeHelper.ReloadElementTheme(this, this.RequestedTheme);
            }
        }

        private void ViewModel_PrayerTimeEntered(PrayerTimeViewModel prayerTime)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                var config = ViewModel.WidgetSettings.Settings.GetPrayerConfig(prayerTime.Key);
                var file = config.EffectiveAdhanFile();
                var adhanRequested = !string.IsNullOrEmpty(file);

                if (adhanRequested)
                {
                    Log.Information("Adhan requested for " + prayerTime.Key);
                    var session = new AudioPlayerSession
                    {
                        File = file,
                        Tag = AdhanSoundTag,
                    };
                    PlaySound(session); 
                }

                if (prayerTime.Key != nameof(Data.PrayerTimes.Shuruq) && ViewModel.WidgetSettings.Settings.EnablePrayerTimeToast)
                {
                    Notification.NotificationManager.SendTimeEnteredToast(prayerTime.Key, adhanRequested);
                }
            });
        }

        private void ViewModel_NearNotificationStarted()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                bool repeat = ViewModel.WidgetSettings.Settings.RepeatNotificationSound;
                var file = ViewModel.WidgetSettings.Settings.NotificationSoundFilePath;
                var session = new AudioPlayerSession
                {
                    File = file,
                    Loop = repeat,
                    Tag = NearNotificationTag,
                };
                PlaySound(session);

                if (ViewModel.WidgetSettings.Settings.EnableReminderToast)
                {
                    var prayer = ViewModel.DisplayedTime.Key;
                    var time = ViewModel.DisplayedTime.Time;
                    var playingSound = currentAudioSession is not null;
                    Notification.NotificationManager.SendReminderToast(prayer, time, playingSound);
                }
            });
        }

        private void ViewModel_NearNotificationStopped()
        {
            DispatcherQueue.TryEnqueue(() => currentAudioSession?.End());
        }

        private void PlaySound(AudioPlayerSession session)
        {
            bool started = AudioPlayer.Play(session);

            if (started)
            {
                currentAudioSession = session;
                session.Ended += AudioSession_Ended;
            }
        }

        private void AudioSession_Ended()
        {
            currentAudioSession.Ended -= AudioSession_Ended;
            currentAudioSession = null;
        }

        private void WidgetSettings_Updated(bool apiSettingsUpdated)
        {
            UpdateNotificationSound();
#if PACKAGED
            if (isMain)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, InvalidateLockScreenTimer);
            }
#endif
        }

        private void LocaleManager_CurrentChanged(object sender, EventArgs e)
        {
            UpdateDirection();
        }

        private void Flyout_Opened(object sender, object e)
        {
            Log.Information("Flyout opened");
            //flyoutContent.Focus(FocusState.Programmatic);
        }

        private void Flyout_Closed(object sender, object e)
        {
            Log.Information("Flyout closed");

            toggle.IsChecked = false;

            if (ViewModel.WidgetSettings.IsOpen && ViewModel.WidgetSettings.Settings.IsConfigured)
            {
                ViewModel.WidgetSettings.Cancel.Execute(null);
            }
        }

        private void InvalidateOrientation()
        {
            if (Orientation == Orientation.Horizontal)
            {
                Margin = SystemInfos.IsWindows11_OrLater ? new Thickness(4, 2, 4, 2) : new Thickness(4, 0, 4, 0);
                MaxHeight = 40;
                ClearValue(MaxWidthProperty);
            }
            else
            {
                Margin = new Thickness(0, 4, 0, 4);
                MaxWidth = 40;
                ClearValue(MaxHeightProperty);
                shouldBeCompactHorizontally = false;
            }

            UpdateDisplayMode();

            var taskbarLocation = SystemInfos.TaskbarPosition();
            flyout.Placement = taskbarLocation switch
            {
                TaskbarLocation.Left => FlyoutPlacementMode.Right,
                TaskbarLocation.Top => FlyoutPlacementMode.Bottom,
                TaskbarLocation.Right => FlyoutPlacementMode.Left,
                TaskbarLocation.Bottom => FlyoutPlacementMode.Top,
                _ => FlyoutPlacementMode.Auto
            };
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (Orientation == Orientation.Horizontal)
            {
                var needCompactH = finalSize.Height < grid.MaxHeight;

                if (shouldBeCompactHorizontally != needCompactH)
                {
                    shouldBeCompactHorizontally = needCompactH;
                    DispatcherQueue.TryEnqueue(UpdateDisplayMode);
                }
            }

            return base.ArrangeOverride(finalSize);
        }

        private void UpdateDisplayMode()
        {
            if (!this.IsLoaded)
            {
                return;
            }

            DisplayMode displayMode = Orientation == Orientation.Horizontal ? DisplayMode.Default : DisplayMode.DefaultVertical;

            if (shouldBeCompactHorizontally)
            {
                displayMode = !ViewModel.WidgetSettings.Realtime.ShowCountdown
                    ? DisplayMode.CompactHorizontalNoCountdown
                    : ViewModel.WidgetSettings.Realtime.IsCompactHorizontalFull
                        ? DisplayMode.CompactHorizontalFull
                        : DisplayMode.CompactHorizontal;
            }
            else if (!ViewModel.WidgetSettings.Realtime.ShowCountdown)
            {
                displayMode = DisplayMode.CompactNoCountdown;
            }
            else if (ViewModel.WidgetSettings.Realtime.UseCompactMode)
            {
                displayMode = DisplayMode.Compact;
            }

            if (displayMode == currentDisplayMode)
            {
                return;
            }

            bool success = VisualStateManager.GoToState(this, displayMode.ToString(), false);

            if (success)
            {
                currentDisplayMode = displayMode;
                DisplayModeChanged?.Invoke(displayMode);
            }
        }

        private void UpdateNotificationSound()
        {
            if (!isMain)
            {
                return;
            }

            var filePath = ViewModel.WidgetSettings.Settings.NotificationSoundFilePath;

            // Do we have a running notification sound?
            if (currentAudioSession?.Tag == NearNotificationTag)
            {
                // Yes, we have

                // Did the file path change?
                if (!string.Equals(currentAudioSession.File, filePath, StringComparison.InvariantCultureIgnoreCase))
                {
                    // Yes,

                    // Stop current sound
                    currentAudioSession.End();
                }
                else
                {
                    return;
                }
            }

            // Start playing if we have notification
            if (!string.IsNullOrEmpty(filePath) && ViewModel.DisplayedTime?.State == PrayerTimeState.Near)
            {
                ViewModel_NearNotificationStarted();
            }
        }

        private void UpdateDirection()
        {
            var dir = LocaleManager.Default.CurrentCulture.TextInfo.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            btngrid.FlowDirection = dir;
            flyoutContent.FlowDirection = dir;
        }

        private void UpdateDisplayMenu()
        {
            Log.Information("Updating Display context-menu");
            int count = 0;
            var primaryItem = displayFlyoutSubItem.Items[0] as RadioMenuFlyoutItem;
            var allDisplaysItem = displayFlyoutSubItem.Items[1] as RadioMenuFlyoutItem;

            // Using displayFlyoutSubItem.Items.Clear() then calling displayFlyoutSubItem.Items.Add(primaryItem) causes crash
            // So primaryItem and allDisplaysItem need to stay in the list all the time
            foreach (var item in displayFlyoutSubItem.Items.ToArray())
            {
                if (ReferenceEquals(item, primaryItem) || ReferenceEquals(item, allDisplaysItem))
                    continue;

                displayFlyoutSubItem.Items.Remove(item);
            }

            primaryItem.IsChecked = ViewModel.WidgetSettings.Settings.Display == "PRIMARY";
            allDisplaysItem.IsChecked = ViewModel.WidgetSettings.Settings.Display == TaskBarManager.AllDisplaysOption;

            foreach (var display in DisplayHelper.AvailableDisplays)
            {
                var item = new RadioMenuFlyoutItem()
                {
                    Text = display.Summary,
                    GroupName = displayGroupName,
                    Command = TaskBarManager.SetDisplay,
                    CommandParameter = display.Display.DevicePath,
                    IsChecked = ViewModel.WidgetSettings.Settings.Display == display.Display.DevicePath,
                };
                displayFlyoutSubItem.Items.Add(item);
                count++;
            }

            Log.Information($"Added {count} sub-item's");

            foreach (var item in displayFlyoutSubItem.Items.OfType<RadioMenuFlyoutItem>())
            {
                // avoid interacting with an already selected option
                item.IsHitTestVisible = item.IsTabStop = !item.IsChecked;
            }

            displayFlyoutSubItem.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ToggleButton_Checked(object sender, RoutedEventArgs e)
        {
            FlyoutBase.ShowAttachedFlyout((FrameworkElement)sender);
        }

#if PACKAGED
        private void InvalidateLockScreenTimer()
        {
            try
            {
                Log.Information("Invalidating lock screen timer");

                if (ViewModel.WidgetSettings.Settings.ShowContentOnLockScreen)
                {
                    if (lockScreenTimer is null)
                    {
                        Log.Information("Creating a timer for lock screen");
                        lockScreenTimer = new DispatcherTimer();
                        lockScreenTimer.Interval = TimeSpan.FromMinutes(1);
                        lockScreenTimer.Tick += LockScreenTimer_Tick;
                        lockScreenTimer.Start();
                    }

                    UpdateLockScreen();
                }
                else
                {
                    DestroyLockScreenTimer();
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, $"An exception was thrown during lock screen timer invalidation: {ex?.Message}");
            }
        }

        private void DestroyLockScreenTimer()
        {
            if (lockScreenTimer is not null)
            {
                Log.Information("Destroying the lock screen timer");
                lockScreenTimer.Stop();
                lockScreenTimer.Tick -= LockScreenTimer_Tick;
                lockScreenTimer = null;
            }

            TileUpdateManager.CreateTileUpdaterForApplication().Clear();
        }

        private void LockScreenTimer_Tick(object sender, object e)
        {
            UpdateLockScreen();
        }

        private void UpdateLockScreen()
        {
            try
            {
                if (!ViewModel.WidgetSettings.Settings.IsConfigured)
                {
                    return;
                }

                if (ViewModel.HasError)
                {
                    TileUpdateManager.CreateTileUpdaterForApplication().Clear();
                    return;
                }

                Log.Information("Updating the content on the lock screen");

                string line3 = (afterTB.Visibility == Visibility.Visible ? afterTB : sinceTB).Text + " " + countdownTB.Text;
                string content = $"<tile><visual version=\"4\"><binding template=\"TileWide\">" +
                    $"<text id=\"1\">{prayerTB.Text}</text>" +
                    $"<text id=\"2\">{timeTB.Text}</text>" +
                    $"<text id=\"3\">{line3}</text>" +
                    $"</binding></visual></tile>";
                var tileXml = new XmlDocument();
                tileXml.LoadXml(content);
                var notification = new TileNotification(tileXml);
                TileUpdateManager.CreateTileUpdaterForApplication().Update(notification);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, $"An error occured while updating lock screen: {ex?.Message}");
            }
        }
#endif
    }

    public enum DisplayMode
    {
        Default,
        DefaultVertical,
        Compact,
        CompactNoCountdown,
        CompactHorizontal,
        CompactHorizontalFull,
        CompactHorizontalNoCountdown
    }
}
