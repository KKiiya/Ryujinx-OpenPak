using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Ryujinx.Ava.UI.ViewModels;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.Input.HLE;
using System;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;

namespace Ryujinx.Ava.UI.Windows
{
    /// <summary>
    /// [OpenPak] Shows the page of a web applet over the game. It is a separate window because the
    /// running game is a native child window that paints over anything drawn in the main one.
    /// </summary>
    public partial class WebAppletWindow : StyleableWindow
    {
        private static readonly TimeSpan _openTimeout = TimeSpan.FromSeconds(20);

        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MainWindow _parent;
        private readonly NpadManager _npadManager;

        public WebAppletWindow()
        {
            InitializeComponent();
        }

        private WebAppletWindow(MainWindow parent, string title, Uri url) : this()
        {
            _parent = parent;
            _npadManager = parent.ViewModel.AppHost?.NpadManager;

            Title = title;
            PageTitle.Text = title;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowDecorations = Avalonia.Controls.WindowDecorations.None;
            FollowParent();

            NativeWebView webView = new();
            webView.EnvironmentRequested += OnEnvironmentRequested;
            webView.AdapterCreated += (_, _) =>
            {
                Dispatcher.UIThread.UnhandledException -= OnWebViewFailed;
                _ready.TrySetResult(true);
            };
            webView.NewWindowRequested += (_, e) =>
            {
                // There are no tabs here: links that ask for one open in place.
                e.Handled = true;

                if (e.Request != null)
                {
                    webView.Navigate(e.Request);
                }
            };
            webView.Source = url;
            PageHost.Children.Add(webView);
        }

        /// <summary>
        /// Opens a page over the main window. Must not be called from the UI thread.
        /// </summary>
        /// <returns>A handle that closes the window, or null if no web view could be created</returns>
        public static IDisposable Open(MainWindow parent, string title, Uri url, Action onClosed)
        {
            TaskCompletionSource<WebAppletWindow> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

            Dispatcher.UIThread.Post(() =>
            {
                WebAppletWindow window = null;

                try
                {
                    window = new WebAppletWindow(parent, title, url);
                    window.ShowOverParent();
                    opened.TrySetResult(window);
                }
                catch (Exception ex)
                {
                    Logger.Warning?.Print(LogClass.UI, $"Could not open the web applet window: {ex.Message}");
                    window?.Close();
                    opened.TrySetResult(null);
                }
            });

            WebAppletWindow result = opened.Task.GetAwaiter().GetResult();

            if (result == null)
            {
                return null;
            }

            if (!result._ready.Task.Wait(_openTimeout) || !result._ready.Task.Result)
            {
                Logger.Warning?.Print(LogClass.UI, "No web view is available on this system.");
                Dispatcher.UIThread.Post(result.Close);

                return null;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (result.IsVisible)
                {
                    result.Closed += (_, _) => onClosed();
                }
                else
                {
                    onClosed();
                }
            });

            return new Handle(result);
        }

        private void ShowOverParent()
        {
            _npadManager?.BlockInputUpdates();
            _parent.PositionChanged += OnParentMoved;
            _parent.PropertyChanged += OnParentPropertyChanged;
            _parent.ViewModel.PropertyChanged += OnViewModelPropertyChanged;

            Dispatcher.UIThread.UnhandledException += OnWebViewFailed;

            Closed += (_, _) =>
            {
                Dispatcher.UIThread.UnhandledException -= OnWebViewFailed;
                _ready.TrySetResult(false);
                _parent.PositionChanged -= OnParentMoved;
                _parent.PropertyChanged -= OnParentPropertyChanged;
                _parent.ViewModel.PropertyChanged -= OnViewModelPropertyChanged;

                try
                {
                    _npadManager?.UnblockInputUpdates();
                }
                catch (ObjectDisposedException)
                {
                    // The game may have ended while the page was open.
                }

                _parent.Activate();
                _parent.ViewModel.RendererHostControl?.Focus();
            };

            _ = ShowDialog(_parent);
        }

        // The web view reports that it can't start (missing or broken runtime) by throwing on the
        // dispatcher, which would take the emulator and the running game down with it.
        private void OnWebViewFailed(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            if (e.Exception.StackTrace?.Contains("Avalonia.Controls.NativeWebView", StringComparison.Ordinal) != true)
            {
                return;
            }

            e.Handled = true;
            Logger.Warning?.Print(LogClass.UI, $"The web view could not start: {e.Exception.Message}");
            _ready.TrySetResult(false);
        }

        private static void OnEnvironmentRequested(object sender, WebViewEnvironmentRequestedEventArgs e)
        {
            // The pages receive the account token, so nothing of them is kept between uses.
            switch (e)
            {
                case WindowsWebView2EnvironmentRequestedEventArgs webView2:
                    // The default is next to the program, which may not be writable.
                    webView2.UserDataFolder = Path.Combine(AppDataManager.BaseDirPath, "webview");
                    webView2.IsInPrivateModeEnabled = true;
                    break;
                case AppleWKWebViewEnvironmentRequestedEventArgs webKit:
                    webKit.NonPersistentDataStore = true;
                    break;
                case GtkWebViewEnvironmentRequestedEventArgs gtk:
                    gtk.EphemeralDataManager = true;
                    break;
            }
        }

        private void FollowParent()
        {
            Width = _parent.ClientSize.Width;
            Height = _parent.ClientSize.Height;
            Position = _parent.PointToScreen(new Point());
        }

        private void OnParentMoved(object sender, PixelPointEventArgs e) => FollowParent();

        private void OnParentPropertyChanged(object sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == ClientSizeProperty)
            {
                FollowParent();
            }
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsGameRunning) && !_parent.ViewModel.IsGameRunning)
            {
                Dispatcher.UIThread.Post(Close);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (!e.Handled && e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void CloseButton_OnClick(object sender, RoutedEventArgs e) => Close();

        private sealed class Handle(WebAppletWindow window) : IDisposable
        {
            public void Dispose() => Dispatcher.UIThread.Post(window.Close);
        }
    }
}
