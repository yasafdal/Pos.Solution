using Microsoft.AspNetCore.Components.WebView;
using POS.Client.Services;

namespace POS.Client
{
    public partial class MainPage : ContentPage
    {
        private Action? _applyWebViewBg;

        public MainPage()
        {
            InitializeComponent();
            blazorWebView.BlazorWebViewInitialized += OnBlazorWebViewInitialized;
            ApplyHostBackground();

            if (PosThemeService.Instance is { } themeService)
            {
                themeService.OnChange += HandleThemeChanged;
            }
        }

        private void OnBlazorWebViewInitialized(object? sender, BlazorWebViewInitializedEventArgs e)
        {
#if WINDOWS
            _applyWebViewBg = () =>
            {
                bool isLight = PosThemeService.Instance?.IsEffectiveLight ?? false;
                e.WebView.DefaultBackgroundColor = isLight
                    ? global::Windows.UI.Color.FromArgb(255, 243, 245, 249)
                    : global::Windows.UI.Color.FromArgb(255, 12, 14, 18);
            };
            _applyWebViewBg();
#elif ANDROID
            _applyWebViewBg = () =>
            {
                bool isLight = PosThemeService.Instance?.IsEffectiveLight ?? false;
                e.WebView.SetBackgroundColor(isLight
                    ? global::Android.Graphics.Color.Rgb(243, 245, 249)
                    : global::Android.Graphics.Color.Rgb(12, 14, 18));
            };
            _applyWebViewBg();
#endif
        }

        private void HandleThemeChanged()
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                ApplyHostBackground();
                _applyWebViewBg?.Invoke();
            });
        }

        private void ApplyHostBackground()
        {
            bool isLight = PosThemeService.Instance?.IsEffectiveLight ?? false;
            BackgroundColor = Color.FromArgb(isLight ? "#F3F5F9" : "#0C0E12");
        }
    }
}
