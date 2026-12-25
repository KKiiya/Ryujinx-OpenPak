using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DynamicData;
using FluentAvalonia.UI.Controls;
using Gommon;
using Ryujinx.Ava.Common;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.Input;
using Ryujinx.Ava.Systems;
using Ryujinx.Ava.Systems.AppLibrary;
using Ryujinx.Ava.Systems.Configuration;
using Ryujinx.Ava.Systems.Configuration.UI;
using Ryujinx.Ava.UI.Applet;
using Ryujinx.Ava.UI.Helpers;
using Ryujinx.Ava.UI.Models;
using Ryujinx.Ava.UI.ViewModels;
using Ryujinx.Ava.UI.Views.Misc;
using Ryujinx.Ava.Utilities;
using Ryujinx.Common;
using Ryujinx.Common.Helper;
using Ryujinx.Common.Logging;
using Ryujinx.Common.UI;
using Ryujinx.Graphics.Gpu;
using Ryujinx.HLE.FileSystem;
using Ryujinx.HLE.HOS;
using Ryujinx.HLE.HOS.Applets.MyPage;
using Ryujinx.HLE.HOS.Services.Account.Acc;
using Ryujinx.Input.HLE;
using Ryujinx.Input.SDL3;
using Ryujinx.Input;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.Ava.UI.Windows
{
    public partial class MainWindow : StyleableAppWindow
    {
        public MainWindowViewModel ViewModel { get; }

        internal readonly AvaHostUIHandler UiHandler;

        private bool _isLoading;
        private bool _applicationsLoadedOnce;
        private double _windowStartupWidthDelta;
        private double _windowStartupHeightDelta;

        private UserChannelPersistence _userChannelPersistence;
        private static bool _deferLoad;
        private static string _launchPath;
        private static string _launchApplicationId;
        private static bool _startFullscreen;
        private IDisposable _appLibraryAppsSubscription;

        public VirtualFileSystem VirtualFileSystem { get; private set; }
        public ContentManager ContentManager { get; private set; }
        public AccountManager AccountManager { get; private set; }

        public LibHacHorizonManager LibHacHorizonManager { get; private set; }

        public InputManager InputManager { get; private set; }

        public SettingsWindow SettingsWindow { get; set; }

        public bool IsOpenPakDashboardOpen => OpenPakDashboardOverlay.IsVisible || _openpakGameDashboardWindow?.IsVisible == true;

        private Point _openpakDashboardResizeStart;
        private double _openpakDashboardResizeWidth;
        private double _openpakDashboardResizeHeight;
        private double _openpakDashboardResizeOffsetX;
        private double _openpakDashboardResizeOffsetY;
        private int _openpakDashboardResizeDirectionX;
        private int _openpakDashboardResizeDirectionY;
        private bool _isResizingOpenPakDashboard;
        private Point _openpakDashboardMoveStart;
        private double _openpakDashboardMoveOffsetX;
        private double _openpakDashboardMoveOffsetY;
        private bool _isMovingOpenPakDashboard;
        private bool _dashboardBlockedGameInput;
        private bool _openpakDashboardTakesFocus;
        private OpenPakProfileView _activeOpenPakDashboard;
        private Avalonia.Controls.Window _openpakGameDashboardWindow;
        private Border _openpakGameDashboardFrame;
        private Point _gameDashboardResizeStart;
        private double _gameDashboardResizeWidth;
        private double _gameDashboardResizeHeight;
        private double _gameDashboardResizeOffsetX;
        private double _gameDashboardResizeOffsetY;
        private int _gameDashboardResizeDirectionX;
        private int _gameDashboardResizeDirectionY;
        private bool _isResizingGameDashboard;
        private Point _gameDashboardMoveStart;
        private double _gameDashboardMoveOffsetX;
        private double _gameDashboardMoveOffsetY;
        private bool _isMovingGameDashboard;

        /// <summary>Shows or hides the OpenPak dashboard in the main window over the renderer.</summary>
        public void ToggleOpenPakDashboard()
        {
            if (IsOpenPakDashboardOpen)
            {
                CloseOpenPakDashboard();

                return;
            }

            OpenPakProfileView dashboard = new(ViewModel.IsGameRunning);
            _activeOpenPakDashboard = dashboard;
            dashboard.CloseRequested += (_, _) => CloseOpenPakDashboard();
            AttachDashboardMoveHandlers(dashboard);
            SuspendGameControllerInputForDashboard();

            int savedWidth = ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardWidth.Value;
            int savedHeight = ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardHeight.Value;

            if (ViewModel.IsGameRunning)
            {
                OpenGameDashboardWindow(dashboard, savedWidth, savedHeight);
                return;
            }

            OpenPakDashboardContent.Content = dashboard;
            if (savedWidth >= 700 && savedHeight >= 400)
            {
                OpenPakDashboardFrame.Width = savedWidth;
                OpenPakDashboardFrame.Height = savedHeight;
                OpenPakDashboardFrame.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
                OpenPakDashboardFrame.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            }
            else
            {
                // Fit the default dashboard to the requested 3-column by 2-row
                // friend layout, including the navigation rail and outer margins.
                OpenPakDashboardFrame.Width = 1100;
                OpenPakDashboardFrame.Height = 780;
                OpenPakDashboardFrame.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
                OpenPakDashboardFrame.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            }

            OpenPakDashboardFrame.RenderTransform = new Avalonia.Media.TranslateTransform();
            OpenPakDashboardOverlay.IsVisible = true;

            // Persist the initial friend-grid size on first use.
            if (savedWidth < 700 || savedHeight < 400)
            {
                Dispatcher.UIThread.Post(SaveInitialOpenPakDashboardSize, DispatcherPriority.Loaded);
            }
        }

        public void OpenOpenPakInvitesDashboard()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(OpenOpenPakInvitesDashboard);
                return;
            }

            if (!IsOpenPakDashboardOpen)
            {
                ToggleOpenPakDashboard();
            }

            _activeOpenPakDashboard?.ShowInvitesTab();
            if (_openpakGameDashboardWindow?.IsVisible == true)
            {
                _openpakGameDashboardWindow.Activate();
            }
            else
            {
                Activate();
            }
        }

        /// <summary>Routes the firmware's MyPage invite picker into the in-game dashboard.</summary>
        public void OpenGameInvitationDashboard(FriendInvitationRequest request, Action<bool> completed)
        {
            if (request == null || !ViewModel.IsGameRunning)
            {
                completed?.Invoke(false);
                return;
            }

            OpenPakProfileView dashboard = _activeOpenPakDashboard;
            if (dashboard == null)
            {
                dashboard = new OpenPakProfileView(isGameRunning: true);
                _activeOpenPakDashboard = dashboard;
                dashboard.CloseRequested += (_, _) => CloseOpenPakDashboard();
                AttachDashboardMoveHandlers(dashboard);
                SuspendGameControllerInputForDashboard();
                OpenGameDashboardWindow(dashboard,
                    ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardWidth.Value,
                    ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardHeight.Value);
            }

            dashboard.BeginGameInvitation(request, sent =>
            {
                completed?.Invoke(sent);
                // Let the synchronous applet caller resume and return focus to the game.
                Dispatcher.UIThread.Post(CloseOpenPakDashboard);
            });
        }

        private void OpenGameDashboardWindow(OpenPakProfileView dashboard, int savedWidth, int savedHeight)
        {
            double overlayWidth = Math.Max(700, ClientSize.Width);
            double overlayHeight = Math.Max(400, ClientSize.Height);
            double maxWidth = Math.Max(700, overlayWidth - 48);
            double maxHeight = Math.Max(400, overlayHeight - 48);
            double width = savedWidth >= 700 ? Math.Min(savedWidth, maxWidth) : Math.Min(1100, maxWidth);
            double height = savedHeight >= 400 ? Math.Min(savedHeight, maxHeight) : Math.Min(780, maxHeight);

            Grid overlay = new()
            {
                Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#B8000000")),
            };
            Border frame = new()
            {
                Width = width,
                Height = height,
                MinWidth = 700,
                MinHeight = 400,
                MaxWidth = Math.Max(700, overlayWidth - 24),
                MaxHeight = Math.Max(400, overlayHeight - 24),
                Margin = new Thickness(24),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Background = Avalonia.Media.Brush.Parse("#FF1E2025"),
                BorderBrush = Avalonia.Media.Brush.Parse("#447F8C9B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                BoxShadow = Avalonia.Media.BoxShadows.Parse("0 12 40 0 #80000000"),
                RenderTransform = new Avalonia.Media.TranslateTransform(),
            };

            Grid frameContent = new() { ClipToBounds = true };
            frameContent.Children.Add(dashboard);
            Border[] grips =
            {
                CreateGameDashboardResizeGrip("TopLeft", Avalonia.Layout.HorizontalAlignment.Left, Avalonia.Layout.VerticalAlignment.Top),
                CreateGameDashboardResizeGrip("TopRight", Avalonia.Layout.HorizontalAlignment.Right, Avalonia.Layout.VerticalAlignment.Top),
                CreateGameDashboardResizeGrip("BottomLeft", Avalonia.Layout.HorizontalAlignment.Left, Avalonia.Layout.VerticalAlignment.Bottom),
                CreateGameDashboardResizeGrip("BottomRight", Avalonia.Layout.HorizontalAlignment.Right, Avalonia.Layout.VerticalAlignment.Bottom),
            };
            foreach (Border grip in grips)
            {
                grip.PointerPressed += GameDashboardResize_PointerPressed;
                grip.PointerMoved += GameDashboardResize_PointerMoved;
                grip.PointerReleased += GameDashboardResize_PointerReleased;
                frameContent.Children.Add(grip);
            }
            frame.Child = frameContent;
            overlay.Children.Add(frame);

            Avalonia.Controls.Window window = new()
            {
                Width = overlayWidth,
                Height = overlayHeight,
                MinWidth = 700,
                MinHeight = 400,
                CanResize = false,
                WindowDecorations = Avalonia.Controls.WindowDecorations.None,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Avalonia.Media.Brushes.Transparent,
                TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
                Content = overlay,
            };

            _openpakGameDashboardWindow = window;
            _openpakGameDashboardFrame = frame;
            _openpakDashboardTakesFocus = true;
            window.Deactivated += (_, _) => _openpakDashboardTakesFocus = false;
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_openpakGameDashboardWindow, window))
                {
                    _openpakGameDashboardWindow = null;
                    _openpakGameDashboardFrame = null;
                    _openpakDashboardTakesFocus = false;
                    RestoreGameControllerInputAfterDashboard();
                }
            };

            try
            {
                window.Show(this);
                window.Activate();
                if (savedWidth < 700 || savedHeight < 400)
                {
                    Dispatcher.UIThread.Post(SaveInitialGameDashboardSize, DispatcherPriority.Loaded);
                }
            }
            catch
            {
                _openpakGameDashboardWindow = null;
                _openpakGameDashboardFrame = null;
                _openpakDashboardTakesFocus = false;
                RestoreGameControllerInputAfterDashboard();
                throw;
            }
        }

        private static Border CreateGameDashboardResizeGrip(string tag, Avalonia.Layout.HorizontalAlignment horizontalAlignment, Avalonia.Layout.VerticalAlignment verticalAlignment)
        {
            return new Border
            {
                Width = 16,
                Height = 16,
                Tag = tag,
                Background = Avalonia.Media.Brushes.Transparent,
                HorizontalAlignment = horizontalAlignment,
                VerticalAlignment = verticalAlignment,
            };
        }

        private void AttachDashboardMoveHandlers(OpenPakProfileView dashboard)
        {
            Grid handle = dashboard.DashboardDragHandle;
            handle.PointerPressed += DashboardMove_PointerPressed;
            handle.PointerMoved += DashboardMove_PointerMoved;
            handle.PointerReleased += DashboardMove_PointerReleased;
        }

        private void DashboardMove_PointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (sender is not Control handle)
            {
                return;
            }

            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed ||
                e.Source is Control source &&
                (source is Avalonia.Controls.Button ||
                 source.GetVisualAncestors().Any(ancestor => ancestor is Avalonia.Controls.Button)))
            {
                return;
            }

            if (_openpakGameDashboardWindow?.IsVisible == true && _openpakGameDashboardFrame is not null)
            {
                _gameDashboardMoveStart = e.GetPosition(_openpakGameDashboardWindow);
                (_gameDashboardMoveOffsetX, _gameDashboardMoveOffsetY) = GetDashboardFrameOffset(_openpakGameDashboardFrame);
                _isMovingGameDashboard = true;
            }
            else if (OpenPakDashboardOverlay.IsVisible)
            {
                _openpakDashboardMoveStart = e.GetPosition(this);
                (_openpakDashboardMoveOffsetX, _openpakDashboardMoveOffsetY) = GetDashboardFrameOffset(OpenPakDashboardFrame);
                _isMovingOpenPakDashboard = true;
            }
            else
            {
                return;
            }

            e.Pointer.Capture(handle);
            e.Handled = true;
        }

        private void DashboardMove_PointerMoved(object sender, PointerEventArgs e)
        {
            if (_isMovingGameDashboard && _openpakGameDashboardWindow is not null && _openpakGameDashboardFrame is not null)
            {
                Point current = e.GetPosition(_openpakGameDashboardWindow);
                SetDashboardFrameOffset(
                    _openpakGameDashboardFrame,
                    _openpakGameDashboardWindow,
                    _gameDashboardMoveOffsetX + current.X - _gameDashboardMoveStart.X,
                    _gameDashboardMoveOffsetY + current.Y - _gameDashboardMoveStart.Y,
                    _openpakGameDashboardFrame.Bounds.Width,
                    _openpakGameDashboardFrame.Bounds.Height);
                e.Handled = true;
            }
            else if (_isMovingOpenPakDashboard)
            {
                Point current = e.GetPosition(this);
                SetDashboardFrameOffset(
                    OpenPakDashboardFrame,
                    OpenPakDashboardOverlay,
                    _openpakDashboardMoveOffsetX + current.X - _openpakDashboardMoveStart.X,
                    _openpakDashboardMoveOffsetY + current.Y - _openpakDashboardMoveStart.Y,
                    OpenPakDashboardFrame.Bounds.Width,
                    OpenPakDashboardFrame.Bounds.Height);
                e.Handled = true;
            }
        }

        private void DashboardMove_PointerReleased(object sender, PointerReleasedEventArgs e)
        {
            if (_isMovingGameDashboard || _isMovingOpenPakDashboard)
            {
                _isMovingGameDashboard = false;
                _isMovingOpenPakDashboard = false;
                e.Pointer.Capture(null);
                e.Handled = true;
            }
        }

        private static (int Horizontal, int Vertical) GetDashboardResizeDirections(Control grip)
        {
            return grip.Tag?.ToString() switch
            {
                "TopLeft" => (-1, -1),
                "TopRight" => (1, -1),
                "BottomLeft" => (-1, 1),
                "BottomRight" => (1, 1),
                _ => throw new InvalidOperationException("Unknown dashboard resize handle."),
            };
        }

        private static double GetDashboardResizeScale(
            double initialWidth,
            double initialHeight,
            double deltaX,
            double deltaY,
            int directionX,
            int directionY,
            double minWidth,
            double maxWidth,
            double minHeight,
            double maxHeight)
        {
            double directedDeltaX = deltaX * directionX;
            double directedDeltaY = deltaY * directionY;
            double scaleDelta = (directedDeltaX * initialWidth + directedDeltaY * initialHeight) /
                                (initialWidth * initialWidth + initialHeight * initialHeight);
            double minScale = Math.Max(minWidth / initialWidth, minHeight / initialHeight);
            double maxScale = Math.Min(maxWidth / initialWidth, maxHeight / initialHeight);

            if (minScale > maxScale)
            {
                minScale = maxScale;
            }

            return Math.Clamp(1 + scaleDelta, minScale, maxScale);
        }

        private static (double X, double Y) GetDashboardFrameOffset(Border frame)
        {
            if (frame.RenderTransform is Avalonia.Media.TranslateTransform transform)
            {
                return (transform.X, transform.Y);
            }

            return (0, 0);
        }

        private static void SetDashboardFrameOffset(Border frame, Control viewport, double x, double y, double width, double height)
        {
            double maxOffsetX = Math.Max(0, (viewport.Bounds.Width - 48 - width) / 2);
            double maxOffsetY = Math.Max(0, (viewport.Bounds.Height - 48 - height) / 2);

            Avalonia.Media.TranslateTransform transform = frame.RenderTransform as Avalonia.Media.TranslateTransform;
            if (transform is null)
            {
                transform = new Avalonia.Media.TranslateTransform();
                frame.RenderTransform = transform;
            }

            transform.X = Math.Clamp(x, -maxOffsetX, maxOffsetX);
            transform.Y = Math.Clamp(y, -maxOffsetY, maxOffsetY);
        }

        private void SaveInitialGameDashboardSize()
        {
            if (_openpakGameDashboardWindow?.IsVisible != true || _openpakGameDashboardFrame is null)
            {
                return;
            }

            SaveGameDashboardSize();
        }

        private void SaveGameDashboardSize()
        {
            if (_openpakGameDashboardFrame is null || _openpakGameDashboardFrame.Bounds.Width < 700 || _openpakGameDashboardFrame.Bounds.Height < 400)
            {
                return;
            }

            ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardWidth.Value = (int)Math.Round(_openpakGameDashboardFrame.Bounds.Width);
            ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardHeight.Value = (int)Math.Round(_openpakGameDashboardFrame.Bounds.Height);
            MainWindowViewModel.SaveConfig();
        }

        private void GameDashboardResize_PointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (_openpakGameDashboardFrame is null || sender is not Control grip || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
            {
                return;
            }

            _gameDashboardResizeStart = e.GetPosition(_openpakGameDashboardWindow);
            _gameDashboardResizeWidth = _openpakGameDashboardFrame.Bounds.Width;
            _gameDashboardResizeHeight = _openpakGameDashboardFrame.Bounds.Height;
            (_gameDashboardResizeOffsetX, _gameDashboardResizeOffsetY) = GetDashboardFrameOffset(_openpakGameDashboardFrame);
            (_gameDashboardResizeDirectionX, _gameDashboardResizeDirectionY) = GetDashboardResizeDirections(grip);
            _isResizingGameDashboard = true;
            e.Pointer.Capture(grip);
            e.Handled = true;
        }

        private void GameDashboardResize_PointerMoved(object sender, PointerEventArgs e)
        {
            if (!_isResizingGameDashboard || _openpakGameDashboardFrame is null || _openpakGameDashboardWindow is null)
            {
                return;
            }

            Point current = e.GetPosition(_openpakGameDashboardWindow);
            double maxWidth = Math.Clamp(_openpakGameDashboardWindow.ClientSize.Width - 48, 700, 2000);
            double maxHeight = Math.Clamp(_openpakGameDashboardWindow.ClientSize.Height - 48, 400, 1400);
            double scale = GetDashboardResizeScale(
                _gameDashboardResizeWidth,
                _gameDashboardResizeHeight,
                current.X - _gameDashboardResizeStart.X,
                current.Y - _gameDashboardResizeStart.Y,
                _gameDashboardResizeDirectionX,
                _gameDashboardResizeDirectionY,
                700,
                maxWidth,
                400,
                maxHeight);
            double width = _gameDashboardResizeWidth * scale;
            double height = _gameDashboardResizeHeight * scale;
            _openpakGameDashboardFrame.Width = width;
            _openpakGameDashboardFrame.Height = height;
            SetDashboardFrameOffset(
                _openpakGameDashboardFrame,
                _openpakGameDashboardWindow,
                _gameDashboardResizeOffsetX + _gameDashboardResizeDirectionX * (width - _gameDashboardResizeWidth) / 2,
                _gameDashboardResizeOffsetY + _gameDashboardResizeDirectionY * (height - _gameDashboardResizeHeight) / 2,
                width,
                height);
            e.Handled = true;
        }

        private void GameDashboardResize_PointerReleased(object sender, PointerReleasedEventArgs e)
        {
            if (_isResizingGameDashboard)
            {
                _isResizingGameDashboard = false;
                SaveGameDashboardSize();
                e.Pointer.Capture(null);
                e.Handled = true;
            }
        }

        private void SaveInitialOpenPakDashboardSize()
        {
            if (!OpenPakDashboardOverlay.IsVisible ||
                OpenPakDashboardFrame.Bounds.Width < 700 ||
                OpenPakDashboardFrame.Bounds.Height < 400)
            {
                return;
            }

            ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardWidth.Value = (int)Math.Round(OpenPakDashboardFrame.Bounds.Width);
            ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardHeight.Value = (int)Math.Round(OpenPakDashboardFrame.Bounds.Height);
            MainWindowViewModel.SaveConfig();
        }

        private void OpenPakDashboardResize_PointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (sender is not Control grip || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
            {
                return;
            }

            _openpakDashboardResizeStart = e.GetPosition(this);
            _openpakDashboardResizeWidth = OpenPakDashboardFrame.Bounds.Width;
            _openpakDashboardResizeHeight = OpenPakDashboardFrame.Bounds.Height;
            (_openpakDashboardResizeOffsetX, _openpakDashboardResizeOffsetY) = GetDashboardFrameOffset(OpenPakDashboardFrame);
            (_openpakDashboardResizeDirectionX, _openpakDashboardResizeDirectionY) = GetDashboardResizeDirections(grip);
            _isResizingOpenPakDashboard = true;
            OpenPakDashboardFrame.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
            OpenPakDashboardFrame.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            OpenPakDashboardFrame.Width = _openpakDashboardResizeWidth;
            OpenPakDashboardFrame.Height = _openpakDashboardResizeHeight;
            e.Pointer.Capture(grip);
            e.Handled = true;
        }

        private void OpenPakDashboardResize_PointerMoved(object sender, PointerEventArgs e)
        {
            if (!_isResizingOpenPakDashboard)
            {
                return;
            }

            Point current = e.GetPosition(this);
            double maxWidth = Math.Clamp(OpenPakDashboardOverlay.Bounds.Width - 48, 700, 2000);
            double maxHeight = Math.Clamp(OpenPakDashboardOverlay.Bounds.Height - 48, 400, 1400);
            double scale = GetDashboardResizeScale(
                _openpakDashboardResizeWidth,
                _openpakDashboardResizeHeight,
                current.X - _openpakDashboardResizeStart.X,
                current.Y - _openpakDashboardResizeStart.Y,
                _openpakDashboardResizeDirectionX,
                _openpakDashboardResizeDirectionY,
                700,
                maxWidth,
                400,
                maxHeight);
            double width = _openpakDashboardResizeWidth * scale;
            double height = _openpakDashboardResizeHeight * scale;
            OpenPakDashboardFrame.Width = width;
            OpenPakDashboardFrame.Height = height;
            SetDashboardFrameOffset(
                OpenPakDashboardFrame,
                OpenPakDashboardOverlay,
                _openpakDashboardResizeOffsetX + _openpakDashboardResizeDirectionX * (width - _openpakDashboardResizeWidth) / 2,
                _openpakDashboardResizeOffsetY + _openpakDashboardResizeDirectionY * (height - _openpakDashboardResizeHeight) / 2,
                width,
                height);
            e.Handled = true;
        }

        private void OpenPakDashboardOverlay_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (double.IsNaN(OpenPakDashboardFrame.Width) || double.IsNaN(OpenPakDashboardFrame.Height))
            {
                return;
            }

            double maxWidth = Math.Clamp(e.NewSize.Width - 48, 700, 2000);
            double maxHeight = Math.Clamp(e.NewSize.Height - 48, 400, 1400);
            double scale = Math.Min(1, Math.Min(
                maxWidth / OpenPakDashboardFrame.Width,
                maxHeight / OpenPakDashboardFrame.Height));
            OpenPakDashboardFrame.Width *= scale;
            OpenPakDashboardFrame.Height *= scale;
            (double offsetX, double offsetY) = GetDashboardFrameOffset(OpenPakDashboardFrame);
            SetDashboardFrameOffset(
                OpenPakDashboardFrame,
                OpenPakDashboardOverlay,
                offsetX,
                offsetY,
                OpenPakDashboardFrame.Width,
                OpenPakDashboardFrame.Height);
        }

        private void OpenPakDashboardResize_PointerReleased(object sender, PointerReleasedEventArgs e)
        {
            if (_isResizingOpenPakDashboard)
            {
                _isResizingOpenPakDashboard = false;
                ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardWidth.Value = (int)Math.Round(OpenPakDashboardFrame.Bounds.Width);
                ConfigurationState.Instance.UI.WindowStartup.OpenPakDashboardHeight.Value = (int)Math.Round(OpenPakDashboardFrame.Bounds.Height);
                MainWindowViewModel.SaveConfig();
                e.Pointer.Capture(null);
                e.Handled = true;
            }
        }

        private void CloseOpenPakDashboard()
        {
            _activeOpenPakDashboard?.CancelPendingGameInvitation();
            _activeOpenPakDashboard = null;
            Avalonia.Controls.Window gameDashboard = _openpakGameDashboardWindow;
            _openpakGameDashboardWindow = null;
            _openpakGameDashboardFrame = null;
            _openpakDashboardTakesFocus = false;
            gameDashboard?.Close();
            OpenPakDashboardOverlay.IsVisible = false;
            OpenPakDashboardContent.Content = null;
            RestoreGameControllerInputAfterDashboard();
        }

        private void SuspendGameControllerInputForDashboard()
        {
            if (!ViewModel.IsGameRunning || ViewModel.AppHost is not { } host || host.NpadManager.InputUpdatesBlocked)
            {
                return;
            }

            host.NpadManager.BlockInputUpdates();
            _dashboardBlockedGameInput = true;
        }

        private void RestoreGameControllerInputAfterDashboard()
        {
            if (!_dashboardBlockedGameInput)
            {
                return;
            }

            try
            {
                if (ViewModel.AppHost is { } host && host.NpadManager.InputUpdatesBlocked)
                {
                    host.NpadManager.UnblockInputUpdates();
                }
            }
            catch (ObjectDisposedException)
            {
                // The game may have ended while the dashboard was open.
            }
            finally
            {
                _dashboardBlockedGameInput = false;
            }
        }

        public static bool ShowKeyErrorOnLoad { get; set; }
        public ApplicationLibrary ApplicationLibrary { get; set; }

        // Correctly size window when 'TitleBar' is enabled (Nov. 14, 2024)
        public readonly double TitleBarHeight;

        public readonly double StatusBarHeight;
        public readonly double MenuBarHeight;

        public MainWindow() : base(useCustomTitleBar: true)
        {
            DataContext = ViewModel = new MainWindowViewModel
            {
                Window = this
            };

            InitializeComponent();
            Load();

            // [OpenPak, HOME Menu work] The HOME Menu starting with the emulator, loaded in the
            // background: the window stays invisible until the menu draws its first frame.
            if (!_deferLoad && Ryujinx.Common.Configuration.OpenPakHomeMenuSettings.AutoStart &&
                Ryujinx.Common.Configuration.OpenPakHomeMenuSettings.LoadInBackground)
            {
                HideUntilHomeMenu();
            }

            UiHandler = new AvaHostUIHandler(this);

            // [OpenPak, HOME Menu work] A nickname or icon changed from the user page of the HOME
            // Menu goes to the OpenPak account first (the account is the source of truth): the
            // same rule as the profile editor of the emulator.
            // [OpenPak, HOME Menu work] "Link an account" on the console (user import): the
            // OpenPak sign-in in the browser, and the picture of the account.
            Ryujinx.Common.Configuration.OpenPakAccountLink.SignIn = () => Ryujinx.Ava.UI.Windows.OpenPakAccountDialog.ShowSignInAsync();
            Ryujinx.Common.Configuration.OpenPakAccountLink.Picture = () =>
            {
                try
                {
                    return Ryujinx.Ava.Common.OpenPakApi.GetAvatarAsync(Ryujinx.Common.Configuration.OpenPakAccount.Pid, null).GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    return null;
                }
            };

            Ryujinx.Ava.Systems.Updater.HookHomeMenuUpdate();

            // [OpenPak] A game started from the HOME Menu gets its BCAT schedules synced like
            // one started from the game list.
            Ryujinx.Common.Configuration.OpenPakHomeLaunch.BeforeStart = id => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
            {
                DynamicData.Kernel.Optional<Ryujinx.Ava.Systems.AppLibrary.ApplicationData> found = ApplicationLibrary.Applications.Lookup(id);
                Ryujinx.Ava.Systems.AppLibrary.ApplicationData app = found.HasValue ? found.Value : null;

                if (app is not null && !Ryujinx.Common.Configuration.OpenPakGames.IsSystemProgram(app.IdString))
                {
                    await Ryujinx.Ava.Common.OpenPakByamlSync.EnsureUpToDateAsync(app);
                }
            });

            Ryujinx.Common.Configuration.OpenPakProfileEdits.Push = (userId, name, image) =>
            {
                if (!Ryujinx.Common.Configuration.OpenPakAccount.IsLinked ||
                    !string.Equals(userId, Ryujinx.Common.Configuration.OpenPakAccount.ProfileUserId, StringComparison.OrdinalIgnoreCase))
                {
                    return true; // a local profile only
                }

                if (name != null)
                {
                    Task<(bool ok, string message)> renamed = Task.Run(() => Ryujinx.Ava.Common.OpenPakApi.SetUsernameAsync(name));

                    if (!renamed.Wait(TimeSpan.FromSeconds(10)) || !renamed.Result.ok)
                    {
                        Logger.Warning?.Print(LogClass.Application, $"[OpenPak] nickname from the HOME Menu refused: {(renamed.IsCompleted ? renamed.Result.message : "no answer")}");

                        return false;
                    }

                    Ryujinx.Common.Configuration.OpenPakAccount.Save(
                        Ryujinx.Common.Configuration.OpenPakAccount.Pid, name,
                        Ryujinx.Common.Configuration.OpenPakAccount.FriendCode,
                        Ryujinx.Common.Configuration.OpenPakAccount.NexToken,
                        isGuest: Ryujinx.Common.Configuration.OpenPakAccount.IsGuest);
                }

                if (image != null)
                {
                    Task<bool> pictured = Task.Run(() => Ryujinx.Ava.Common.OpenPakApi.SetProfileImageAsync(image));

                    if (!pictured.Wait(TimeSpan.FromSeconds(15)) || !pictured.Result)
                    {
                        Logger.Warning?.Print(LogClass.Application, "[OpenPak] icon from the HOME Menu refused by the account.");

                        return false;
                    }
                }

                Logger.Info?.Print(LogClass.Application, $"[OpenPak] profile edited from the HOME Menu sent to the account (name {(name ?? "unchanged")}, icon {(image != null ? "new" : "unchanged")}).");

                return true;
            };

            ViewModel.Title = RyujinxApp.FormatTitle();

            // NOTE: Height of MenuBar and StatusBar is not usable here, since it would still be 0 at this point.
            StatusBarHeight = StatusBarView.StatusBar.MinHeight;
            MenuBarHeight = MenuBar.MinHeight;

            TitleBar.Height = MenuBarHeight;

            // Correctly size window when 'TitleBar' is enabled (Nov. 14, 2024)
            TitleBarHeight = (ConfigurationState.Instance.ShowOldUI ? TitleBar.Height : 0);

            ApplicationList.DataContext = DataContext;
            ApplicationGrid.DataContext = DataContext;
            ApplicationCarousel.DataContext = DataContext;

            SetWindowSizePosition();

            if (Program.PreviewerDetached)
            {
                AvaloniaKeyboardDriver keyboardDriver = new(this, KeyboardInputMode.Semantic);
                keyboardDriver.KeyPressed += PhysicalKeyLabelHelper.ObserveKeyPress;
                InputManager = new InputManager(keyboardDriver, new SDL3GamepadDriver());

                _ = this.GetObservable(IsActiveProperty).Subscribe(it => ViewModel.IsActive = it);
                this.ScalingChanged += OnScalingChanged;
            }
        }

        /// <summary>
        /// Event handler for detecting OS theme change when using "Follow OS theme" option
        /// </summary>
        private static void OnPlatformColorValuesChanged(object sender, PlatformColorValues e)
        {
            if (Application.Current is RyujinxApp app)
                app.ApplyConfiguredTheme(ConfigurationState.Instance.UI.BaseStyle);
        }

        /* protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            if (PlatformSettings != null)
            {
                // Unsubscribe to the ColorValuesChanged event
                PlatformSettings.ColorValuesChanged -= OnPlatformColorValuesChanged;
            }
        } */

        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            base.OnApplyTemplate(e);

            NotificationHelper.SetNotificationManager(this);

            // [OpenPak] Wire the Switch-style in-game toast overlay (a separate transparent, topmost,
            OpenPakNotificationOverlayWindow.Attach(this);

            // [OpenPak] The notifications of the emulator drawn like the console's, over the
            // picture of the running emulation; "update available" while the HOME Menu runs.
            OpenPakConsoleToasts.Target = () => ViewModel?.AppHost?.Device?.Gpu?.Window;
            OpenPakEventNotifications.Console = () => ViewModel?.AppHost?.Device;
            Ryujinx.Ava.Systems.OpenPakUpdateNotifier.Start();
            OpenPakEventNotifications.Initialize(() =>
            {
                if (ViewModel?.AppHost is { } host)
                {
                    host.ScreenshotRequested = true;
                }
            });

            Ryujinx.Ava.Common.OpenPakHistorySync.StartPeriodicPush();

            Executor.ExecuteBackgroundAsync(async () =>
            {
                await Ryujinx.Ava.Common.OpenPakBeta.RefreshAsync();

                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    while (true)
                    {
                        await Ryujinx.Ava.Common.OpenPakApi.TouchSessionAsync();
                        await System.Threading.Tasks.Task.Delay(System.TimeSpan.FromMinutes(2));
                    }
                });

                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    while (true)
                    {
                        await System.Threading.Tasks.Task.Delay(System.TimeSpan.FromMinutes(5));

                        if (Ryujinx.Common.Configuration.OpenPakAccount.IsLinked
                            && !Ryujinx.Common.Configuration.OpenPakServerOverride.IsCustomServer)
                        {
                            try
                            {
                                await Ryujinx.Ava.Common.OpenPakApi.GetProfileSyncAsync();
                            }
                            catch
                            {
                            }
                        }
                    }
                });

                // [OpenPak] Heal a link that predates the profile binding (or a login path
                // that skipped it): bind the linked account to the active local profile so the
                // pseudo / avatar / Mii + "N" badge follow the account and the in-game name
                // matches the identity. Runs on the UI thread; no-op when nothing needs healing.
                await Dispatcher.UIThread.InvokeAsync(
                    Ryujinx.Ava.UI.Views.Main.MainMenuBarView.HealOpenPakProfileAsync);

                await ShowIntelMacWarningAsync();
                if (CommandLineState.FirmwareToInstallPathArg.TryGet(out FilePath fwPath))
                {
                    if (fwPath is { ExistsAsFile: true, Extension: "xci" or "zip" } || fwPath.ExistsAsDirectory)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                            ViewModel.HandleFirmwareInstallation(fwPath));
                        CommandLineState.FirmwareToInstallPathArg = default;
                    }
                    else
                        Logger.Notice.Print(LogClass.UI, "Invalid firmware type provided. Path must be a directory, or a .zip or .xci file.");
                }
            });
        }

        private void OnScalingChanged(object sender, EventArgs e)
        {
            Program.DesktopScaleFactor = this.RenderScaling;
        }

        private void ApplicationLibrary_ApplicationCountUpdated(object sender, ApplicationCountUpdatedEventArgs e)
        {
            LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.StatusBarGamesLoaded, e.NumAppsLoaded, e.NumAppsFound);

            if (e.NumAppsLoaded == e.NumAppsFound)
            {
                // The library is complete: a running HOME Menu lists its titles again. The games
                // reach the list on the interface thread: told once they are all there.
                Dispatcher.UIThread.Post(() =>
                {
                    Ryujinx.HLE.HOS.HomeMenuLibrary.NotifyChanged();

                    // [OpenPak] On the HOME Menu, a game never seen before is told.
                    if (Ryujinx.HLE.HOS.HomeMenuStatus.Running)
                    {
                        TellNewGames();
                    }
                }, DispatcherPriority.Background);
            }

            Dispatcher.UIThread.Post(() =>
            {
                ViewModel.StatusBarProgressValue = e.NumAppsLoaded;
                ViewModel.StatusBarProgressMaximum = e.NumAppsFound;

                if (e.NumAppsFound == 0)
                {
                    StatusBarView.LoadProgressBar.IsVisible = false;
                }

                if (e.NumAppsLoaded == e.NumAppsFound)
                {
                    StatusBarView.LoadProgressBar.IsVisible = false;
                }
            });
        }

        private void ApplicationLibrary_LdnGameDataReceived(LdnGameDataReceivedEventArgs e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                ViewModel.LdnModels = e.LdnData;
                ViewModel.UsableLdnData.Clear();
                foreach (ApplicationData application in ViewModel.Applications.Where(it => it.HasControlHolder))
                {
                    ViewModel.UsableLdnData[application.IdString] = LdnGameModel.GetArrayForApp(e.LdnData, ref application.ControlHolder.Value);

                    UpdateApplicationWithLdnData(application);
                }

                ViewModel.RefreshView();
            });
        }

        private void UpdateApplicationWithLdnData(ApplicationData application)
        {
            if (application.HasControlHolder && ViewModel.UsableLdnData.TryGetValue(application.IdString, out LdnGameModel.Array ldnGameDatas))
            {
                application.PlayerCount = ldnGameDatas.PlayerCount;
                application.GameCount = ldnGameDatas.GameCount;
            }
            else
            {
                application.PlayerCount = 0;
                application.GameCount = 0;
            }
        }

        public async void Application_Opened(object sender, ApplicationOpenedEventArgs args)
        {
            if (args.Application != null)
            {
                ViewModel.SelectedIcon = args.Application.Icon;

                await ViewModel.LoadApplication(args.Application);
            }

            args.Handled = true;
        }

        internal static void DeferLoadApplication(string launchPathArg, string launchApplicationId, bool startFullscreenArg)
        {
            _deferLoad = true;
            _launchPath = launchPathArg;
            _launchApplicationId = launchApplicationId;
            _startFullscreen = startFullscreenArg;
        }

        public void SwitchToGameControl(bool startFullscreen = false)
        {
            ViewModel.ShowLoadProgress = false;
            ViewModel.ShowContent = true;
            ViewModel.IsLoadingIndeterminate = false;

            if (startFullscreen && ViewModel.WindowState is not WindowState.FullScreen)
            {
                ViewModel.ToggleFullscreen();
            }
        }

        public void ShowLoading(bool startFullscreen = false)
        {
            ViewModel.ShowContent = false;
            ViewModel.ShowLoadProgress = true;
            ViewModel.IsLoadingIndeterminate = true;

            if (startFullscreen && ViewModel.WindowState is not WindowState.FullScreen)
            {
                ViewModel.ToggleFullscreen();
            }
        }

        private void Initialize()
        {
            _userChannelPersistence = new UserChannelPersistence();
            VirtualFileSystem = VirtualFileSystem.CreateInstance();
            LibHacHorizonManager = new LibHacHorizonManager();
            ContentManager = new ContentManager(VirtualFileSystem);

            LibHacHorizonManager.InitializeFsServer(VirtualFileSystem);
            LibHacHorizonManager.InitializeArpServer();
            LibHacHorizonManager.InitializeBcatServer();
            LibHacHorizonManager.InitializeSystemClients();

            ApplicationLibrary = new ApplicationLibrary(VirtualFileSystem, ConfigurationState.Instance.System.IntegrityCheckLevel)
            {
                DesiredLanguage = ConfigurationState.Instance.System.Language,
            };

            // Save data created before we supported extra data in directory save data will not work properly if
            // given empty extra data. Luckily some of that extra data can be created using the data from the
            // save data indexer, which should be enough to check access permissions for user saves.
            // Every single save data's extra data will be checked and fixed if needed each time the emulator is opened.
            // Consider removing this at some point in the future when we don't need to worry about old saves.
            VirtualFileSystem.FixExtraData(LibHacHorizonManager.RyujinxClient);

            AccountManager = new AccountManager(LibHacHorizonManager.RyujinxClient, CommandLineState.Profile);

            VirtualFileSystem.ReloadKeySet();

            ApplicationHelper.Initialize(VirtualFileSystem, AccountManager, LibHacHorizonManager.RyujinxClient);
        }

        [SupportedOSPlatform("linux")]
        private static async Task ShowVmMaxMapCountWarning()
        {
            LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.LinuxVmMaxMapCountWarningTextSecondary,
                LinuxHelper.VmMaxMapCount, LinuxHelper.RecommendedVmMaxMapCount);

            await ContentDialogHelper.CreateWarningDialog(
                LocaleManager.Instance[LocaleKeys.LinuxVmMaxMapCountWarningTextPrimary],
                LocaleManager.Instance[LocaleKeys.LinuxVmMaxMapCountWarningTextSecondary]
            );
        }

        [SupportedOSPlatform("linux")]
        private static async Task ShowVmMaxMapCountDialog()
        {
            LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.LinuxVmMaxMapCountDialogTextPrimary,
                LinuxHelper.RecommendedVmMaxMapCount);

            UserResult response = await ContentDialogHelper.ShowTextDialog(
                RyujinxApp.FormatTitle(LocaleKeys.LinuxVmMaxMapCountDialogTitle, false),
                LocaleManager.Instance[LocaleKeys.LinuxVmMaxMapCountDialogTextPrimary],
                LocaleManager.Instance[LocaleKeys.LinuxVmMaxMapCountDialogTextSecondary],
                LocaleManager.Instance[LocaleKeys.LinuxVmMaxMapCountDialogButtonUntilRestart],
                LocaleManager.Instance[LocaleKeys.LinuxVmMaxMapCountDialogButtonPersistent],
                LocaleManager.Instance[LocaleKeys.InputDialogNo],
                (int)FASymbol.Help
            );

            int rc;

            switch (response)
            {
                case UserResult.Ok:
                    rc = LinuxHelper.RunPkExec($"echo {LinuxHelper.RecommendedVmMaxMapCount} > {LinuxHelper.VmMaxMapCountPath}");
                    if (rc == 0)
                    {
                        Logger.Info?.Print(LogClass.Application, $"vm.max_map_count set to {LinuxHelper.VmMaxMapCount} until the next restart.");
                    }
                    else
                    {
                        Logger.Error?.Print(LogClass.Application, $"Unable to change vm.max_map_count. Process exited with code: {rc}");
                    }

                    break;
                case UserResult.No:
                    rc = LinuxHelper.RunPkExec($"echo \"vm.max_map_count = {LinuxHelper.RecommendedVmMaxMapCount}\" > {LinuxHelper.SysCtlConfigPath} && sysctl -p {LinuxHelper.SysCtlConfigPath}");
                    if (rc == 0)
                    {
                        Logger.Info?.Print(LogClass.Application, $"vm.max_map_count set to {LinuxHelper.VmMaxMapCount}. Written to config: {LinuxHelper.SysCtlConfigPath}");
                    }
                    else
                    {
                        Logger.Error?.Print(LogClass.Application, $"Unable to write new value for vm.max_map_count to config. Process exited with code: {rc}");
                    }

                    break;
            }
        }

        /// <summary>
        /// [OpenPak] Starts the HOME Menu of the installed firmware (system title 0100000000001000),
        /// with the games of the library as the titles installed on that console.
        /// </summary>
        public void LaunchHomeMenu()
        {
            // The OpenPak additions are made for one firmware: with another one they are turned
            // off for this start (the player's choice is kept), and the player is told first.
            Ryujinx.HLE.FileSystem.SystemVersion firmware = ViewModel.ContentManager.GetCurrentFirmwareVersion();

            Ryujinx.Common.Configuration.OpenPakHomeMenuVanilla.Firmware = firmware == null ? "" : $"{firmware.Major}.{firmware.Minor}.{firmware.Micro}";

            if (Ryujinx.Common.Configuration.OpenPakHomeMenuVanilla.Forced)
            {
                Logger.Warning?.Print(LogClass.Application, $"HOME Menu: firmware {Ryujinx.Common.Configuration.OpenPakHomeMenuVanilla.Firmware}, the OpenPak additions need {Ryujinx.Common.Configuration.OpenPakHomeMenuVanilla.SupportedFirmware}: turned off.");

                RevealAfterBackgroundLoad();

                Dispatcher.UIThread.Post(async () =>
                {
                    await Ryujinx.Ava.UI.Helpers.ContentDialogHelper.CreateWarningDialog(
                        LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_HomeMenuName],
                        LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_HomeMenuOtherFirmware]
                            .Replace("{0}", Ryujinx.Common.Configuration.OpenPakHomeMenuVanilla.Firmware)
                            .Replace("{1}", Ryujinx.Common.Configuration.OpenPakHomeMenuVanilla.SupportedFirmware));

                    LaunchHomeMenuNow();
                });

                return;
            }

            LaunchHomeMenuNow();
        }

        private void LaunchHomeMenuNow()
        {
            // The menu draws through the shared frame buffers of the system applets.
            Environment.SetEnvironmentVariable("OPENPAK_SHARED_FB", "1");

            // The picture and name of the account onto the local profile BEFORE the menu starts:
            // the menu keeps the first picture it is given for the whole session, so a picture
            // changed on the website stayed old there (3 s at most, the menu starts anyway).
            if (Ryujinx.Common.Configuration.OpenPakAccount.IsLinked)
            {
                try
                {
                    System.Threading.Tasks.Task.Run(() => Ryujinx.Ava.Common.OpenPakApi.GetProfileSyncAsync()).Wait(3000);
                }
                catch
                {
                    // out of reach: the local profile as it is
                }
            }

            Ryujinx.Ava.Utilities.AppletMetadata homeMenu = new(ViewModel.ContentManager, LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_HomeMenuName], 0x0100000000001000);
            Logger.Notice.Print(LogClass.Application, $"[home-menu] resolving qlaunch, content path={homeMenu.GetContentPath(ViewModel.ContentManager)}");
            // No firmware installed (or one without the menu): say so instead of going on.
            if (string.IsNullOrEmpty(homeMenu.GetContentPath(ViewModel.ContentManager)))
            {
                Logger.Error?.Print(LogClass.Application, "HOME Menu: qlaunch not found in the installed firmware.");

                RevealAfterBackgroundLoad();

                _ = Ryujinx.Ava.UI.Helpers.ContentDialogHelper.CreateWarningDialog(
                    LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_HomeMenuName],
                    LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_HomeMenuNoFirmware]);

                return;
            }

            if (homeMenu.CanStart(out ApplicationData homeMenuData, out LibHac.Common.BlitStruct<LibHac.Ns.ApplicationControlProperty> homeMenuNacp))
            {
                // Its own icon on the loading screen, not the generic NCA cartridge.
                ViewModel.SelectedIcon = Ryujinx.Common.EmbeddedResources.Read("Ryujinx/Assets.UIImages.Icon_HomeMenu.png");
                ViewModel.LoadIconRadius = new Avalonia.CornerRadius(36);

                // The menu itself as a title: what the user's own page shows as
                // "playing" while no game runs.
                Ryujinx.Common.Configuration.OpenPakGames.Remember(
                    Ryujinx.Common.Configuration.OpenPakGames.HomeMenuId, "Menu HOME", ViewModel.SelectedIcon);
            }

            // The games of the library are the titles "installed" on that console.
            // A direct launch skips the library scan: the HOME Menu needs it.
            if (!_applicationsLoadedOnce)
            {
                LoadApplications();
            }

            // [OpenPak] Games put in the folders while the emulator was closed are told once the
            // HOME Menu shows; those put in while it runs, at once.
            WatchGameFolders();

            System.Threading.Tasks.Task.Delay(15000).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
            {
                if (Ryujinx.HLE.HOS.HomeMenuStatus.Running)
                {
                    TellNewGames();
                }
            }));

            Ryujinx.HLE.HOS.HomeMenuLibrary.SetProvider(() =>
            {
                List<Ryujinx.HLE.HOS.HomeMenuTitle> titles = [];

                foreach (ApplicationData app in ViewModel.Applications.ToArray())
                {
                    if (app.Id < 0x0100000000010000 || string.IsNullOrEmpty(app.Path) || titles.Exists(t => t.Id == app.Id))
                    {
                        continue;
                    }

                    titles.Add(new Ryujinx.HLE.HOS.HomeMenuTitle
                    {
                        Id = app.Id,
                        Name = app.Name,
                        Path = app.Path,
                        Icon = app.Icon,
                        Nacp = app.HasControlHolder ? app.ControlHolder.ByteSpan.ToArray() : null,
                        UpdatePath = ApplicationLibrary?.FindUpdateConfigurationFor(app.Id).FirstOrDefault(u => u.IsSelected).TitleUpdate?.Path,
                        DlcPaths = ApplicationLibrary?.DownloadableContents.Items
                            .Where(d => d.IsEnabled && d.Dlc.TitleIdBase == (app.Id & ~0x1FFFUL))
                            .Select(d => d.Dlc.ContainerPath).Distinct().ToArray() ?? [],
                        LastPlayed = app.LastPlayed?.ToUniversalTime(),
                    });
                }

                return titles;
            });

            // A game started from the HOME Menu gets its play date here: the emulation itself only
            // records the program it was started with, which is the HOME Menu.
            Ryujinx.HLE.HOS.HomeMenuLibrary.Played = id =>
            {
                ApplicationLibrary.LoadAndSaveMetaData($"{id:x16}", metadata => metadata.UpdatePreGame());

                foreach (ApplicationData app in ViewModel.Applications.ToArray())
                {
                    if (app.Id == id)
                    {
                        app.LastPlayed = DateTime.UtcNow;
                    }
                }
            };

            Ryujinx.HLE.HOS.OpenPakShopDownloads.Changed = ShopDownloadChanged;

            Ryujinx.HLE.HOS.HomeMenuLibrary.Delete = title =>
            {
                bool deleted = Ryujinx.Ava.Systems.OpenPakSoftwareDeletion.Delete(title);

                // The game list is read again: the HOME Menu no longer shows the game.
                Dispatcher.UIThread.Post(LoadApplications);

                return deleted;
            };

            if (homeMenuData != null)
                _ = ViewModel.LoadApplication(homeMenuData, _startFullscreen || Ryujinx.Common.Configuration.OpenPakHomeMenuSettings.Fullscreen, homeMenuNacp);
            else
                Logger.Error?.Print(LogClass.Application, "HOME Menu: qlaunch not found in the installed firmware.");
        }

        private bool _hiddenUntilHomeMenu;

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern nint GetWindowLongPtr(nint hWnd, int index);

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern nint SetWindowLongPtr(nint hWnd, int index, nint value);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(nint hWnd, uint key, byte alpha, uint flags);

        private const int GwlExStyle = -20;
        private const nint WsExLayered = 0x80000;
        private const nint WsExToolWindow = 0x80;

        // Windows: the window is made fully transparent and kept off the taskbar from the start,
        // so nothing of it shows before the menu. Elsewhere, its content is made transparent.
        private void SetHiddenWhileLoading(bool hidden)
        {
            nint handle = OperatingSystem.IsWindows() ? (TryGetPlatformHandle()?.Handle ?? 0) : 0;

            Opacity = hidden ? 0 : 1;

            if (handle == 0)
            {
                return;
            }

            nint style = GetWindowLongPtr(handle, GwlExStyle);

            if (hidden)
            {
                SetWindowLongPtr(handle, GwlExStyle, style | WsExLayered | WsExToolWindow);
                SetLayeredWindowAttributes(handle, 0, 0, 2); // LWA_ALPHA
            }
            else
            {
                SetWindowLongPtr(handle, GwlExStyle, style & ~(WsExLayered | WsExToolWindow));
            }
        }

        private void HideUntilHomeMenu()
        {
            _hiddenUntilHomeMenu = true;
            SetHiddenWhileLoading(true);

            // The window style is set again when the window shows or changes state (a maximised
            // window does): the hiding is applied again until the menu is there.
            Avalonia.Threading.DispatcherTimer keep = new() { Interval = TimeSpan.FromMilliseconds(50) };
            keep.Tick += (_, _) =>
            {
                if (!_hiddenUntilHomeMenu)
                {
                    keep.Stop();

                    return;
                }

                SetHiddenWhileLoading(true);
            };
            keep.Start();

            // Never left invisible: shown after two minutes whatever happens.
            _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ => RevealAfterBackgroundLoad());
        }

        /// <summary>[OpenPak] Shows the window hidden while the HOME Menu loaded.</summary>
        public void RevealAfterBackgroundLoad()
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_hiddenUntilHomeMenu)
                {
                    return;
                }

                _hiddenUntilHomeMenu = false;
                SetHiddenWhileLoading(false);
                Activate();
            });
        }

        private async Task CheckLaunchState()
        {
            // [OpenPak] The "what's new" popup (first launch after an update) needs the main window
            // loaded before a modal can open.
            Logger.Notice.Print(LogClass.Application, $"[home-menu] CheckLaunchState: deferLoad={_deferLoad} path={_launchPath} keyError={ShowKeyErrorOnLoad}");
            bool showPatchNotes = Ryujinx.Ava.Common.OpenPakPatchNotes.ShouldShow();

            if (showPatchNotes)
            {
                RevealAfterBackgroundLoad();

                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    try
                    {
                        // ShowDialog needs this owner window fully loaded; CheckLaunchState can run
                        // before that, so wait for Loaded first (otherwise the modal throws and the
                        // dialog silently never appears).
                        if (!IsLoaded)
                        {
                            System.Threading.Tasks.TaskCompletionSource ready = new();
                            void OnLoaded(object s, Avalonia.Interactivity.RoutedEventArgs e)
                            {
                                Loaded -= OnLoaded;
                                ready.TrySetResult();
                            }

                            Loaded += OnLoaded;
                            if (IsLoaded)
                            {
                                Loaded -= OnLoaded;
                                ready.TrySetResult();
                            }

                            await ready.Task;
                        }

                        await Ryujinx.Ava.Common.OpenPakPatchNotes.ShowAsync();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning?.Print(LogClass.UI, $"[OpenPak] patch-note popup failed: {ex.Message}");
                    }
                });
            }

            if (OperatingSystem.IsLinux() && LinuxHelper.VmMaxMapCount < LinuxHelper.RecommendedVmMaxMapCount)
            {
                Logger.Warning?.Print(LogClass.Application, $"The value of vm.max_map_count is lower than {LinuxHelper.RecommendedVmMaxMapCount}. ({LinuxHelper.VmMaxMapCount})");

                if (LinuxHelper.PkExecPath is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(ShowVmMaxMapCountDialog);
                }
                else
                {
                    await Dispatcher.UIThread.InvokeAsync(ShowVmMaxMapCountWarning);
                }
            }

            Logger.Notice.Print(LogClass.Application, "[home-menu] startup popups done");
            if (!ShowKeyErrorOnLoad)
            {
                // [OpenPak, HOME Menu work] "Start the HOME Menu with the emulator".
                if (!_deferLoad && Ryujinx.Common.Configuration.OpenPakHomeMenuSettings.AutoStart)
                {
                    await Dispatcher.UIThread.InvokeAsync(LaunchHomeMenu);
                }

                if (_deferLoad)
                {
                    _deferLoad = false;

                    // [OpenPak, HOME Menu work] "@home-menu" boots qlaunch (system title
                    // 0100000000001000) from the installed firmware, the way the Mii editor is.
                    // Development entry point only: there is no menu item for it.
                    if (_launchPath == "@home-menu")
                    {
                        LaunchHomeMenu();
                    }
                    else if (ApplicationLibrary.TryGetApplicationsFromFile(_launchPath, out List<ApplicationData> applications))
                    {
                        ApplicationData applicationData;

                        if (_launchApplicationId != null)
                        {
                            applicationData = applications.FirstOrDefault(application => application.IdString == _launchApplicationId);

                            if (applicationData != null)
                            {
                                ViewModel.SelectedApplication = applicationData;
                                await ViewModel.LoadApplication(applicationData, _startFullscreen);
                            }
                            else
                            {
                                Logger.Error?.Print(LogClass.Application, $"Couldn't find requested application id '{_launchApplicationId}' in '{_launchPath}'.");
                                await Dispatcher.UIThread.InvokeAsync(async () => await UserErrorDialog.ShowUserErrorDialog(UserError.ApplicationNotFound));
                            }
                        }
                        else
                        {
                            applicationData = applications[0];
                            ViewModel.SelectedApplication = applicationData;
                            await ViewModel.LoadApplication(applicationData, _startFullscreen);
                        }
                    }
                    else
                    {
                        Logger.Error?.Print(LogClass.Application, $"Couldn't find any application in '{_launchPath}'.");
                        await Dispatcher.UIThread.InvokeAsync(async () => await UserErrorDialog.ShowUserErrorDialog(UserError.ApplicationNotFound));
                    }
                }
            }
            else
            {
                ShowKeyErrorOnLoad = false;

                await Dispatcher.UIThread.InvokeAsync(async () => await UserErrorDialog.ShowUserErrorDialog(UserError.NoKeys));
            }

            if (!Updater.CanUpdate() || CommandLineState.HideAvailableUpdates)
                return;

            switch (ConfigurationState.Instance.UpdateCheckerType.Value)
            {
                // [OpenPak] Both paths go to the OpenPak release page instead of the Ryujinx
                // update server, which has no idea this fork exists.
                case UpdaterType.PromptAtStartup:
                    await Updater.BeginOpenPakUpdateAsync()
                        .Catch(task => Logger.Error?.Print(LogClass.Application, $"Updater Error: {task.Exception}"));
                    break;
                case UpdaterType.CheckInBackground:
                    bool available = await Updater.OpenPakUpdateAvailableAsync();

                    Dispatcher.UIThread.Post(() => RyujinxApp.MainWindow.ViewModel.UpdateAvailable = available);

                    break;
            }
        }

        private void Load()
        {
            StatusBarView.VolumeStatus.Click += VolumeStatus_CheckedChanged;

            ApplicationGrid.DataContext = ApplicationList.DataContext = ApplicationCarousel.DataContext = ViewModel;

            ApplicationGrid.ApplicationOpened += Application_Opened;
            ApplicationList.ApplicationOpened += Application_Opened;
            ApplicationCarousel.ApplicationOpened += Application_Opened;
        }

        private void SetWindowSizePosition()
        {
            if (!ConfigurationState.Instance.RememberWindowState)
            {
                // Correctly size window when 'TitleBar' is enabled (Nov. 14, 2024)
                ViewModel.WindowHeight = (720 + StatusBarHeight + MenuBarHeight + TitleBarHeight) * Program.WindowScaleFactor;
                ViewModel.WindowWidth = 1280 * Program.WindowScaleFactor;

                WindowState = WindowState.Normal;
                WindowStartupLocation = WindowStartupLocation.CenterScreen;

                return;
            }

            PixelPoint savedPoint = new(ConfigurationState.Instance.UI.WindowStartup.WindowPositionX,
                                        ConfigurationState.Instance.UI.WindowStartup.WindowPositionY);

            ViewModel.WindowHeight = ConfigurationState.Instance.UI.WindowStartup.WindowSizeHeight * Program.WindowScaleFactor;
            ViewModel.WindowWidth = ConfigurationState.Instance.UI.WindowStartup.WindowSizeWidth * Program.WindowScaleFactor;

            ViewModel.WindowState = ConfigurationState.Instance.UI.WindowStartup.WindowMaximized.Value ? WindowState.Maximized : WindowState.Normal;

            if (Screens.All.Any(screen => screen.Bounds.Contains(savedPoint)))
            {
                Position = savedPoint;
            }
            else
            {
                Logger.Warning?.Print(LogClass.Application, "Failed to find valid start-up coordinates. Defaulting to primary monitor center.");
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
        }

        private void SaveWindowSizePosition()
        {
            ConfigurationState.Instance.UI.WindowStartup.WindowMaximized.Value = WindowState == WindowState.Maximized;

            // Only save rectangle properties if the window is not in a maximized state.
            if (WindowState != WindowState.Maximized)
            {
                // Since scaling is being applied to the loaded settings from disk (see SetWindowSizePosition() above), scaling should be removed from width/height before saving out to disk
                // as well - otherwise anyone not using a 1.0 scale factor their window will increase in size with every subsequent launch of the program when scaling is applied (Nov. 14, 2024)
                ConfigurationState.Instance.UI.WindowStartup.WindowSizeHeight.Value = (int)((Height - _windowStartupHeightDelta) / Program.WindowScaleFactor);
                ConfigurationState.Instance.UI.WindowStartup.WindowSizeWidth.Value = (int)((Width - _windowStartupWidthDelta) / Program.WindowScaleFactor);

                ConfigurationState.Instance.UI.WindowStartup.WindowPositionX.Value = Position.X;
                ConfigurationState.Instance.UI.WindowStartup.WindowPositionY.Value = Position.Y;
            }

            MainWindowViewModel.SaveConfig();
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);

            // The window style is set again on show: the hiding is applied once it is there.
            if (_hiddenUntilHomeMenu)
            {
                SetHiddenWhileLoading(true);
            }

            Initialize();

            _windowStartupWidthDelta = Math.Max(0, Width - ViewModel.WindowWidth);
            _windowStartupHeightDelta = Math.Max(0, Height - ViewModel.WindowHeight);

            // Subscribe to the ColorValuesChanged event
            /* if (PlatformSettings != null)
            {
                PlatformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
            } */

            ViewModel.Initialize(
                ContentManager,
                StorageProvider,
                ApplicationLibrary,
                VirtualFileSystem,
                AccountManager,
                InputManager,
                _userChannelPersistence,
                LibHacHorizonManager,
                UiHandler,
                ShowLoading,
                SwitchToGameControl,
                SetMainContent,
                this);

            ApplicationLibrary.ApplicationCountUpdated += ApplicationLibrary_ApplicationCountUpdated;
            _appLibraryAppsSubscription?.Dispose();
            _appLibraryAppsSubscription = ApplicationLibrary.Applications
                    .Connect()
                    .ObserveOn(SynchronizationContext.Current!)
                    .Bind(ViewModel.Applications)
                    .OnItemAdded(UpdateApplicationWithLdnData)
                    .Subscribe();
            ApplicationLibrary.LdnGameDataReceived += ApplicationLibrary_LdnGameDataReceived;

            ConfigurationState.Instance.Multiplayer.Mode.Event += (sender, evt) =>
            {
                _ = Task.Run(ViewModel.ApplicationLibrary.RefreshLdn);
            };

            ConfigurationState.Instance.Multiplayer.LdnServer.Event += (sender, evt) =>
            {
                _ = Task.Run(ViewModel.ApplicationLibrary.RefreshLdn);
            };
            _ = Task.Run(ViewModel.ApplicationLibrary.RefreshLdn);

            ViewModel.RefreshFirmwareStatus();

            // Load applications if no application was requested by the command line
            if (!_deferLoad)
            {
                LoadApplications();
            }

            _ = CheckLaunchState();
        }

        private void SetMainContent(Control content = null)
        {
            content ??= GameLibrary;

            if (MainContent.Content != content)
            {
                // Load applications while switching to the GameLibrary if we haven't done that yet
                if (!_applicationsLoadedOnce && content == GameLibrary)
                {
                    LoadApplications();
                }

                MainContent.Content = content;
            }
        }

        public static void UpdateGraphicsConfig()
        {
#pragma warning disable IDE0055 // Disable formatting
            GraphicsConfig.ResScale                   = ConfigurationState.Instance.Graphics.ResScale == -1 
                ? ConfigurationState.Instance.Graphics.ResScaleCustom 
                : ConfigurationState.Instance.Graphics.ResScale;
            GraphicsConfig.MaxAnisotropy              = ConfigurationState.Instance.Graphics.MaxAnisotropy;
            GraphicsConfig.ShadersDumpPath            = ConfigurationState.Instance.Graphics.ShadersDumpPath;
            GraphicsConfig.EnableShaderCache          = ConfigurationState.Instance.Graphics.EnableShaderCache;
            GraphicsConfig.EnableTextureRecompression = ConfigurationState.Instance.Graphics.EnableTextureRecompression;
            GraphicsConfig.EnableMacroHLE             = ConfigurationState.Instance.Graphics.EnableMacroHLE;
#pragma warning restore IDE0055
        }

        private void VolumeStatus_CheckedChanged(object sender, RoutedEventArgs e)
        {
            if (ViewModel.IsGameRunning && sender is ToggleSplitButton volumeSplitButton)
            {
                if (!volumeSplitButton.IsChecked)
                {
                    ViewModel.AppHost.Device.SetVolume(ViewModel.VolumeBeforeMute);
                }
                else
                {
                    ViewModel.VolumeBeforeMute = ViewModel.AppHost.Device.GetVolume();
                    ViewModel.AppHost.Device.SetVolume(0);
                }

                ViewModel.Volume = ViewModel.AppHost.Device.GetVolume();
            }
        }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            if (!ViewModel.IsClosing && ViewModel.AppHost != null && ConfigurationState.Instance.ShowConfirmExit)
            {
                e.Cancel = true;

                ConfirmExit();

                return;
            }

            ViewModel.IsClosing = true;

            if (ViewModel.AppHost != null)
            {
                ViewModel.AppHost.AppExit -= ViewModel.AppHost_AppExit;
                ViewModel.AppHost.AppExit += (_, _) =>
                {
                    ViewModel.AppHost = null;

                    Dispatcher.UIThread.Post(async () =>
                    {
                        MainContent = null;

                        await System.Threading.Tasks.Task.Run(() =>
                            Ryujinx.HLE.HOS.Services.Olsc.OlscHost.WaitForPending(System.TimeSpan.FromSeconds(30)));
                        await Ryujinx.Ava.Common.OpenPakHistorySync.PushAsync("window-close");
                        Ryujinx.Ava.Common.OpenPakHistorySync.StopPeriodicPush();

                        Close();
                    });
                };
                ViewModel.AppHost?.Stop();

                e.Cancel = true;

                return;
            }

            if (ConfigurationState.Instance.RememberWindowState)
            {
                SaveWindowSizePosition();
            }

            ApplicationLibrary.CancelLoading();
            InputManager.Dispose();
            _appLibraryAppsSubscription?.Dispose();
            Program.Exit();

            base.OnClosing(e);
        }

        private void ConfirmExit()
        {
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                ViewModel.IsClosing = await ContentDialogHelper.CreateExitDialog();

                if (ViewModel.IsClosing)
                {
                    Close();
                }
            });
        }

        // [OpenPak, HOME Menu work] The games of the library never seen before, told as notifications.
        private void TellNewGames()
        {
            List<(ulong, string, byte[])> titles = ViewModel.Applications.ToArray()
                .Where(app => app.Id >= 0x0100000000010000)
                .Select(app => (app.Id, app.Name, app.Icon))
                .ToList();

            System.Threading.Tasks.Task.Run(() => OpenPakEventNotifications.LibraryLoaded(titles));
        }

        // [OpenPak] A download of the eShop: told when it starts or fails; once installed, the
        // library is read again, which tells the new game and shows it in the HOME Menu.
        private void ShopDownloadChanged(Ryujinx.HLE.HOS.OpenPakShopDownloadState state, ulong id, string name)
        {
            if (state != Ryujinx.HLE.HOS.OpenPakShopDownloadState.Installed)
            {
                OpenPakEventNotifications.ShopDownload(name, state == Ryujinx.HLE.HOS.OpenPakShopDownloadState.Failed);

                return;
            }

            // A reading in progress began before the file was there: this one waits for it.
            System.Threading.SpinWait.SpinUntil(() => !_isLoading, TimeSpan.FromMinutes(2));
            Dispatcher.UIThread.Post(LoadApplications);
        }

        // [OpenPak, HOME Menu work] While the HOME Menu runs, a game put in a game folder is added
        // at once: the library is read again (the HOME Menu then lists it) and the game is told.
        private readonly List<System.IO.FileSystemWatcher> _gameFolderWatchers = [];
        private System.Threading.Timer _gameFolderSettle;

        private void WatchGameFolders()
        {
            if (_gameFolderWatchers.Count > 0)
            {
                return;
            }

            foreach (string folder in ConfigurationState.Instance.UI.GameDirs.Value ?? [])
            {
                if (!System.IO.Directory.Exists(folder))
                {
                    continue;
                }

                try
                {
                    System.IO.FileSystemWatcher watcher = new(folder)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = System.IO.NotifyFilters.FileName | System.IO.NotifyFilters.Size,
                    };

                    System.IO.FileSystemEventHandler changed = (_, e) => GameFileChanged(e.FullPath);

                    watcher.Created += changed;
                    watcher.Renamed += (_, e) => GameFileChanged(e.FullPath);
                    watcher.EnableRaisingEvents = true;

                    _gameFolderWatchers.Add(watcher);
                }
                catch (Exception e)
                {
                    Logger.Warning?.Print(LogClass.Application, $"[OpenPak] game folder not watched ({folder}): {e.Message}");
                }
            }
        }

        private void GameFileChanged(string path)
        {
            string extension = System.IO.Path.GetExtension(path).ToLowerInvariant();

            if (extension is not (".nsp" or ".xci" or ".nsz" or ".xcz" or ".nro" or ".nca") || !Ryujinx.HLE.HOS.HomeMenuStatus.Running)
            {
                return;
            }

            // A copy in progress fires many times: read once it has settled.
            _gameFolderSettle?.Dispose();
            _gameFolderSettle = new System.Threading.Timer(_ => Dispatcher.UIThread.Post(LoadApplications), null, 4000, System.Threading.Timeout.Infinite);
        }

        public void LoadApplications()
        {
            _applicationsLoadedOnce = true;

            StatusBarView.LoadProgressBar.IsVisible = true;
            ViewModel.StatusBarProgressMaximum = 0;
            ViewModel.StatusBarProgressValue = 0;

            LocaleManager.Instance.UpdateAndGetDynamicValue(LocaleKeys.StatusBarGamesLoaded, 0, 0);

            ReloadGameList();
        }

        public void ToggleFileType(string fileType)
        {
            switch (fileType)
            {
                case "NSP":
                    ConfigurationState.Instance.UI.ShownFileTypes.NSP.Toggle();
                    break;
                case "PFS0":
                    ConfigurationState.Instance.UI.ShownFileTypes.PFS0.Toggle();
                    break;
                case "XCI":
                    ConfigurationState.Instance.UI.ShownFileTypes.XCI.Toggle();
                    break;
                case "NCA":
                    ConfigurationState.Instance.UI.ShownFileTypes.NCA.Toggle();
                    break;
                case "NRO":
                    ConfigurationState.Instance.UI.ShownFileTypes.NRO.Toggle();
                    break;
                case "NSO":
                    ConfigurationState.Instance.UI.ShownFileTypes.NSO.Toggle();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(fileType);
            }

            ConfigurationState.Instance.ToFileFormat().SaveConfig(Program.ConfigurationPath);
            LoadApplications();
        }

        private void ReloadGameList()
        {
            if (_isLoading)
            {
                return;
            }

            _isLoading = true;

            Thread applicationLibraryThread = new(() =>
            {
                ApplicationLibrary.DesiredLanguage = ConfigurationState.Instance.System.Language;

                List<string> gameDirs = [.. ConfigurationState.Instance.UI.GameDirs.Value ?? []];

                // [OpenPak] What the OpenPak eShop installed.
                if (System.IO.Directory.Exists(Ryujinx.HLE.HOS.OpenPakShopDownloads.Folder))
                {
                    gameDirs.Add(Ryujinx.HLE.HOS.OpenPakShopDownloads.Folder);
                }

                ApplicationLibrary.LoadApplications(gameDirs);

                List<string> autoloadDirs = ConfigurationState.Instance.UI.AutoloadDirs.Value;
                autoloadDirs.ForEach(dir => Logger.Info?.Print(LogClass.Application, $"Auto loading DLC & updates from: {dir}"));
                if (autoloadDirs.Count > 0)
                {
                    int updatesLoaded = ApplicationLibrary.AutoLoadTitleUpdates(autoloadDirs, out int updatesRemoved);
                    int dlcLoaded = ApplicationLibrary.AutoLoadDownloadableContents(autoloadDirs, out int dlcRemoved);

                    ShowNewContentAddedDialog(dlcLoaded, dlcRemoved, updatesLoaded, updatesRemoved);
                }

                Executor.ExecuteBackgroundAsync(ApplicationLibrary.RefreshTotalTimePlayedAsync);

                _isLoading = false;
                _ = OpenPakOnlineCounts.RefreshAsync();

                // [OpenPak] Covers a catalogue that finished downloading while the list was loading.
                _ = OpenPakServiceCatalog.PublishAsync();
            })
            {
                Name = "GUI.ApplicationLibraryThread",
                IsBackground = true,
            };
            applicationLibraryThread.Start();
        }

        private static void ShowNewContentAddedDialog(int numDlcAdded, int numDlcRemoved, int numUpdatesAdded, int numUpdatesRemoved)
        {
            string[] messages =
            [
                numDlcRemoved > 0 ? string.Format(LocaleManager.Instance[LocaleKeys.Dialog_ContentLoading_DLCRemovedMessage], numDlcRemoved): null,
                numDlcAdded > 0 ? string.Format(LocaleManager.Instance[LocaleKeys.Dialog_ContentLoading_DLCAddedMessage], numDlcAdded): null,
                numUpdatesRemoved > 0 ? string.Format(LocaleManager.Instance[LocaleKeys.Dialog_ContentLoading_UpdatesRemovedMessage], numUpdatesRemoved): null,
                numUpdatesAdded > 0 ? string.Format(LocaleManager.Instance[LocaleKeys.Dialog_ContentLoading_UpdatesAddedMessage], numUpdatesAdded) : null
            ];

            string msg = String.Join("\r\n", messages);

            if (String.IsNullOrWhiteSpace(msg))
                return;

            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                await ContentDialogHelper.ShowTextDialog(
                    LocaleManager.Instance[LocaleKeys.DialogConfirmationTitle],
                    msg,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    LocaleManager.Instance[LocaleKeys.InputDialogOk],
                    (int)FASymbol.Checkmark);
            });
        }

        private static bool _intelMacWarningShown = !RunningPlatform.IsIntelMac;

        public static async Task ShowIntelMacWarningAsync()
        {
            if (_intelMacWarningShown)
                return;

            await Dispatcher.UIThread.InvokeAsync(async () => await ContentDialogHelper.CreateWarningDialog(
                "Intel Mac Warning",
                "Intel Macs are not supported and will not work properly.\nIf you continue, do not come to our Discord asking for support;\nand do not report bugs on the GitHub. They will be closed."));

            _intelMacWarningShown = true;
        }

        private void AppWindow_OnGotFocus(object sender, FocusChangedEventArgs e)
        {
            if (ViewModel.AppHost is null)
                return;

            if (!_focusLoss.Active)
                return;

            switch (_focusLoss.Type)
            {
                case FocusLostType.BlockInput:
                    {
                        if (!ViewModel.AppHost.NpadManager.InputUpdatesBlocked)
                        {
                            _focusLoss = default;
                            return;
                        }

                        ViewModel.AppHost.NpadManager.UnblockInputUpdates();
                        _focusLoss = default;
                        break;
                    }
                case FocusLostType.MuteAudio:
                    {
                        if (!ViewModel.AppHost.Device.IsAudioMuted())
                        {
                            _focusLoss = default;
                            return;
                        }

                        ViewModel.AppHost.Device.SetVolume(ViewModel.VolumeBeforeMute);

                        _focusLoss = default;
                        break;
                    }
                case FocusLostType.BlockInputAndMuteAudio:
                    {
                        if (!ViewModel.AppHost.Device.IsAudioMuted())
                            goto case FocusLostType.BlockInput;

                        ViewModel.AppHost.Device.SetVolume(ViewModel.VolumeBeforeMute);
                        ViewModel.AppHost.NpadManager.UnblockInputUpdates();

                        _focusLoss = default;
                        break;
                    }
                case FocusLostType.PauseEmulation:
                    {
                        if (!ViewModel.AppHost.Device.System.IsPaused)
                        {
                            _focusLoss = default;
                            return;
                        }

                        ViewModel.AppHost.Resume();

                        _focusLoss = default;
                        break;
                    }
            }
        }

        private (FocusLostType Type, bool Active) _focusLoss;

        private void AppWindow_OnLostFocus(object sender, RoutedEventArgs e)
        {
            // Showing the owned dashboard window moves keyboard focus away from this host,
            // but it must not trigger Ryujinx's configured focus-loss pause/mute action.
            if (_openpakDashboardTakesFocus)
            {
                return;
            }

            if (ConfigurationState.Instance.FocusLostActionType.Value is FocusLostType.DoNothing)
                return;

            if (ViewModel.AppHost is null)
                return;

            switch (ConfigurationState.Instance.FocusLostActionType.Value)
            {
                case FocusLostType.BlockInput:
                    {
                        if (ViewModel.AppHost.NpadManager.InputUpdatesBlocked)
                            return;

                        ViewModel.AppHost.NpadManager.BlockInputUpdates();
                        _focusLoss = (FocusLostType.BlockInput, ViewModel.AppHost.NpadManager.InputUpdatesBlocked);
                        break;
                    }
                case FocusLostType.MuteAudio:
                    {
                        if (ViewModel.AppHost.Device.GetVolume() is 0)
                            return;

                        ViewModel.VolumeBeforeMute = ViewModel.AppHost.Device.GetVolume();
                        ViewModel.AppHost.Device.SetVolume(0);
                        _focusLoss = (FocusLostType.MuteAudio, ViewModel.AppHost.Device.GetVolume() is 0f);
                        break;
                    }
                case FocusLostType.BlockInputAndMuteAudio:
                    {
                        if (ViewModel.AppHost.Device.GetVolume() is 0)
                            goto case FocusLostType.BlockInput;

                        ViewModel.VolumeBeforeMute = ViewModel.AppHost.Device.GetVolume();
                        ViewModel.AppHost.Device.SetVolume(0);
                        ViewModel.AppHost.NpadManager.BlockInputUpdates();
                        _focusLoss = (FocusLostType.BlockInputAndMuteAudio, ViewModel.AppHost.Device.GetVolume() is 0f && ViewModel.AppHost.NpadManager.InputUpdatesBlocked);
                        break;
                    }
                case FocusLostType.PauseEmulation:
                    {
                        if (ViewModel.AppHost.Device.System.IsPaused)
                            return;

                        ViewModel.AppHost.Pause();
                        _focusLoss = (FocusLostType.PauseEmulation, ViewModel.AppHost.Device.System.IsPaused);
                        break;
                    }
            }
        }
    }
}
