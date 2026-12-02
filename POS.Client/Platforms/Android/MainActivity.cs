using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using AndroidX.Core.View;
using Microsoft.Maui.Storage;
using POS.Client.Services;

namespace POS.Client
{
    [Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
    public class MainActivity : MauiAppCompatActivity
    {
        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            if (Window is not { } window)
                return;

            // Keep edge-to-edge consistent across Android API 21-36 and apply system insets explicitly.
            WindowCompat.SetDecorFitsSystemWindows(window, false);

            bool initialIsLight = ResolveInitialIsLight();
            ApplySystemBarsTheme(initialIsLight);

            if (FindViewById<global::Android.Views.View>(global::Android.Resource.Id.Content) is { } contentView)
            {
                ViewCompat.SetOnApplyWindowInsetsListener(contentView, new SystemBarInsetsListener());
                ViewCompat.RequestApplyInsets(contentView);
            }
        }

        public override void OnConfigurationChanged(Configuration newConfig)
        {
            base.OnConfigurationChanged(newConfig);
            bool isNight = (newConfig.UiMode & UiMode.NightMask) == UiMode.NightYes;
            PosThemeService.Instance?.NotifyPlatformThemeChanged(isNight);
        }

        public void ApplySystemBarsTheme(bool isLight)
        {
            if (Window is not { } window)
                return;

            var rootBg = isLight
                ? global::Android.Graphics.Color.Rgb(243, 245, 249) // #f3f5f9
                : global::Android.Graphics.Color.Rgb(12, 14, 18);   // #0c0e12

            var decorView = window.DecorView;
            decorView.SetBackgroundColor(rootBg);

            if (WindowCompat.GetInsetsController(window, decorView) is { } controller)
            {
                controller.AppearanceLightStatusBars = isLight;
                controller.AppearanceLightNavigationBars = isLight;
            }

            if (FindViewById<global::Android.Views.View>(global::Android.Resource.Id.Content) is { } contentView)
            {
                contentView.SetBackgroundColor(rootBg);
            }
        }

        private bool ResolveInitialIsLight()
        {
            if (PosThemeService.Instance is { } svc)
                return svc.IsEffectiveLight;

            var pref = Preferences.Default.Get(PosThemeService.PreferenceStorageKey, "system");
            if (string.Equals(pref, "light", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(pref, "dark", StringComparison.OrdinalIgnoreCase))
                return false;

            var uiMode = Resources?.Configuration?.UiMode & UiMode.NightMask;
            return uiMode == UiMode.NightNo;
        }

        private sealed class SystemBarInsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
        {
            public WindowInsetsCompat? OnApplyWindowInsets(global::Android.Views.View? v, WindowInsetsCompat? insets)
            {
                if (v is null || insets is null)
                    return insets;

                var barsAndCutout = insets.GetInsets(
                    WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout());
                var ime = insets.GetInsets(WindowInsetsCompat.Type.Ime());

                if (barsAndCutout is null)
                    return insets;

                int bottom = ime is not null
                    ? Math.Max(barsAndCutout.Bottom, ime.Bottom)
                    : barsAndCutout.Bottom;

                // Set absolute padding once on the native root view; returning Consumed prevents CSS double-insets.
                v.SetPadding(barsAndCutout.Left, barsAndCutout.Top, barsAndCutout.Right, bottom);
                return WindowInsetsCompat.Consumed;
            }
        }
    }
}
