using Microsoft.JSInterop;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;

namespace POS.Client.Services
{
    public enum PosThemePreference
    {
        System,
        Light,
        Dark
    }

    public sealed class PosThemeService
    {
        public const string PreferenceStorageKey = "POS_ThemePreference";

        public static PosThemeService? Instance { get; private set; }

#if WINDOWS
        private readonly global::Windows.UI.ViewManagement.UISettings? _uiSettings;
#endif

        public PosThemePreference Preference { get; private set; }

        public string PreferenceKeyString => Preference switch
        {
            PosThemePreference.Light => "light",
            PosThemePreference.Dark => "dark",
            _ => "system"
        };

        public bool IsSystemDark { get; private set; }

        public string SystemThemeLabel => IsSystemDark ? "Dark" : "Light";

        public string EffectiveTheme => Preference switch
        {
            PosThemePreference.Light => "light",
            PosThemePreference.Dark => "dark",
            _ => IsSystemDark ? "dark" : "light"
        };

        public bool IsEffectiveLight => string.Equals(EffectiveTheme, "light", StringComparison.Ordinal);

        public event Action? OnChange;

        public PosThemeService()
        {
            Instance = this;
            var raw = Preferences.Default.Get(PreferenceStorageKey, "system");
            Preference = ParsePreference(raw);

#if WINDOWS
            try
            {
                _uiSettings = new global::Windows.UI.ViewManagement.UISettings();
                _uiSettings.ColorValuesChanged += (_, _) => NotifyPlatformThemeChanged();
            }
            catch
            {
                // Ignore if WinRT UISettings is unavailable in headless host.
            }
#endif

            IsSystemDark = DetectSystemIsDark();
        }

        public static PosThemePreference ParsePreference(string? value)
        {
            if (string.Equals(value, "light", StringComparison.OrdinalIgnoreCase))
                return PosThemePreference.Light;
            if (string.Equals(value, "dark", StringComparison.OrdinalIgnoreCase))
                return PosThemePreference.Dark;
            return PosThemePreference.System;
        }

        public bool DetectSystemIsDark()
        {
#if ANDROID
            try
            {
                var uiMode = global::Android.App.Application.Context?.Resources?.Configuration?.UiMode
                             & global::Android.Content.Res.UiMode.NightMask;
                if (uiMode == global::Android.Content.Res.UiMode.NightYes)
                    return true;
                if (uiMode == global::Android.Content.Res.UiMode.NightNo)
                    return false;
            }
            catch
            {
            }
#elif WINDOWS
            try
            {
                var settings = _uiSettings ?? new global::Windows.UI.ViewManagement.UISettings();
                var bg = settings.GetColorValue(global::Windows.UI.ViewManagement.UIColorType.Background);
                return (bg.R + bg.G + bg.B) < 382;
            }
            catch
            {
            }
#endif
            var appTheme = Application.Current?.PlatformAppTheme ?? AppTheme.Dark;
            return appTheme != AppTheme.Light;
        }

        public void NotifyPlatformThemeChanged(bool? platformIsDarkOverride = null)
        {
            var newIsSystemDark = platformIsDarkOverride ?? DetectSystemIsDark();
            var previousEffective = EffectiveTheme;
            var systemChanged = newIsSystemDark != IsSystemDark;
            IsSystemDark = newIsSystemDark;

            if (!systemChanged && string.Equals(previousEffective, EffectiveTheme, StringComparison.Ordinal))
                return;

            ApplyNativePlatformTheme();
            OnChange?.Invoke();
        }

        public async Task SetPreferenceAsync(PosThemePreference preference, IJSRuntime? js = null)
        {
            Preference = preference;
            IsSystemDark = DetectSystemIsDark();
            Preferences.Default.Set(PreferenceStorageKey, PreferenceKeyString);
            ApplyNativePlatformTheme();

            if (js is not null)
            {
                await SyncToDomAsync(js);
            }

            OnChange?.Invoke();
        }

        public async ValueTask SyncToDomAsync(IJSRuntime js)
        {
            try
            {
                await js.InvokeVoidAsync("posTheme.apply", PreferenceKeyString, EffectiveTheme);
            }
            catch
            {
                // Ignore transient JS interop disconnects during WebView navigation/disposal.
            }
        }

        public void ApplyNativePlatformTheme()
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    if (Application.Current is { } app)
                    {
                        app.UserAppTheme = Preference switch
                        {
                            PosThemePreference.Light => AppTheme.Light,
                            PosThemePreference.Dark => AppTheme.Dark,
                            _ => AppTheme.Unspecified
                        };
                    }
#if ANDROID
                    if (Platform.CurrentActivity is MainActivity mainActivity)
                    {
                        mainActivity.ApplySystemBarsTheme(IsEffectiveLight);
                    }
#endif
                }
                catch
                {
                }
            });
        }
    }
}
