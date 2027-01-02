// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Prowl.Rosetta;

/// <summary>
/// Static localization entry point. Call Loc.Configure() once at startup, then Loc.Get() from anywhere.
/// </summary>
public static partial class Loc
{
    private static readonly List<ILocalizationProvider> s_providers = [];
    // locale → (key → value)
    private static readonly Dictionary<string, Dictionary<string, string>> s_cache = [];
    // Recursive, because providers are loaded under the write lock and a provider may itself look up a translation.
    private static readonly ReaderWriterLockSlim s_lock = new(LockRecursionPolicy.SupportsRecursion);

    private static string s_currentLocale = "en";
    private static string s_fallbackLocale = "en";
    private static MissingKeyBehavior s_missingKeyBehavior = MissingKeyBehavior.ReturnFallback;

    // Hot reload state.
    private static readonly Timer s_timer = CreateReloadTimer();
    private static int s_retryCount = 0;
    private const int InitialDelayInMs = 100;
    private const int MaxRetryCount = 3;
    private const int RetryDelayInMs = 400;

    // Async local rather than thread static, so a scope follows its code across awaits and never leaks onto
    // whatever else runs on the thread it started on.
    private static readonly AsyncLocal<string?> s_scopedLocale = new();

    /// <summary>The currently active locale.</summary>
    public static string CurrentLocale => s_scopedLocale.Value ?? s_currentLocale;

    /// <summary>The fallback locale used when a key is missing in the current locale.</summary>
    public static string FallbackLocale => s_fallbackLocale;

    /// <summary>Fired when the global locale changes. Args: (oldLocale, newLocale).</summary>
    public static event Action<string, string>? LocaleChanged;

    /// <summary>Fired when a key is not found. Args: (locale, key).</summary>
    public static event Action<string, string>? MissingKey;

    #region Configuration

    /// <summary>
    /// Configure Rosetta. Call once at startup.
    /// </summary>
    /// <param name="configure">A callback that receives a <see cref="LocConfig"/> to set the fallback locale, initial locale, providers and missing-key behavior.</param>
    /// <remarks>
    /// Meant to be called once at startup, before other threads use <see cref="Loc"/>. It holds the lock while it
    /// replaces the configuration, so a hot reload that fires meanwhile cannot see it half replaced.
    /// </remarks>
    public static void Configure(Action<LocConfig> configure)
    {
        // The callback is the caller's code, so it runs before the lock is taken.
        var config = new LocConfig();
        configure(config);

        s_lock.EnterWriteLock();
        try
        {
            // Unbind any previous event handlers.
            foreach (ILocalizationProvider provider in s_providers)
                provider.Changed -= OnProviderTranslationsChanged;

            s_cache.Clear();
            LocaleChanged = null;
            MissingKey = null;
            s_scopedLocale.Value = null;

            s_fallbackLocale = config.Fallback ?? "en";
            s_missingKeyBehavior = config.MissingBehavior;
            s_currentLocale = config.InitialLocale ?? s_fallbackLocale;
            s_providers.Clear();
            s_providers.AddRange(config.Providers);

            // Pre-load current and fallback
            LoadLocale(s_currentLocale);
            if (s_currentLocale != s_fallbackLocale)
                LoadLocale(s_fallbackLocale);

            // Bind event handlers for all providers.
            foreach (ILocalizationProvider provider in s_providers)
                provider.Changed += OnProviderTranslationsChanged;
        }
        finally
        {
            s_lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Switch the active locale. Loads translations from all providers.
    /// Raises <see cref="LocaleChanged"/> if the locale actually changed.
    /// </summary>
    /// <param name="locale">The locale identifier to switch to (e.g. "en", "fr").</param>
    public static void SetLocale(string locale)
    {
        string previousLocale;
        s_lock.EnterWriteLock();
        try
        {
            if (s_currentLocale == locale) return;
            LoadLocale(locale);
            previousLocale = s_currentLocale;
            s_currentLocale = locale;
        }
        finally
        {
            s_lock.ExitWriteLock();
        }

        // Never call user-provided callbacks inside a lock.
        LocaleChanged?.Invoke(previousLocale, locale);
    }

    /// <summary>
    /// Add a provider at runtime (after Configure). Useful for plugins, custom editor
    /// scripts, or game code that wants to register its own translations without
    /// re-configuring the entire system. Later providers override earlier ones on
    /// key conflicts. Automatically reloads the cache.
    /// </summary>
    /// <param name="provider">The provider to register.</param>
    public static void AddProvider(ILocalizationProvider provider)
    {
        s_lock.EnterWriteLock();
        try
        {
            s_providers.Add(provider);
            provider.Changed += OnProviderTranslationsChanged;
            ReloadInternal();
        }
        finally
        {
            s_lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Force reload all cached translations for the current locale.
    /// </summary>
    /// <remarks>The fallback locale is reloaded as well.</remarks>
    public static void Reload()
    {
        s_lock.EnterWriteLock();
        try
        {
            ReloadInternal();
        }
        finally
        {
            s_lock.ExitWriteLock();
        }
    }

    // Loads every locale in use again, and keeps the old translations when a provider fails.
    private static void ReloadInternal()
    {
        KeyValuePair<string, Dictionary<string, string>>[] previous = [.. s_cache];
        s_cache.Clear();

        try
        {
            LoadLocale(s_currentLocale);
            LoadLocale(s_fallbackLocale);
            foreach ((string locale, _) in previous)
                LoadLocale(locale);
        }
        catch
        {
            s_cache.Clear();
            foreach ((string locale, Dictionary<string, string> translations) in previous)
                s_cache[locale] = translations;
            throw;
        }
    }

    /// <summary>
    /// Temporarily override the locale for the current thread.
    /// </summary>
    /// <param name="locale">The locale identifier to use within the scope. Its translations are loaded if not already cached.</param>
    /// <returns>An <see cref="IDisposable"/> that restores the previous scoped locale when disposed.</returns>
    public static IDisposable BeginScope(string locale)
    {
        s_lock.EnterUpgradeableReadLock();
        try
        {
            if (!s_cache.ContainsKey(locale))
            {
                s_lock.EnterWriteLock();
                try
                {
                    LoadLocale(locale);
                }
                finally
                {
                    s_lock.ExitWriteLock();
                }
            }
        }
        finally
        {
            s_lock.ExitUpgradeableReadLock();
        }

        return new LocaleScope(locale);
    }

    #endregion

    #region Lookup

    /// <summary>
    /// Get a translated string by key.
    /// </summary>
    /// <param name="key">The translation key.</param>
    /// <returns>The translated string, or the result of the configured missing-key behavior if the key is not found.</returns>
    /// <exception cref="KeyNotFoundException">The key was not found and the missing-key behavior is <see cref="MissingKeyBehavior.Throw"/>.</exception>
    public static string Get(string key) => Resolve(key, CurrentLocale);

    /// <summary>
    /// Get a translated string with named interpolation.
    /// Values are taken from the properties of the args object.
    /// </summary>
    /// <param name="key">The translation key.</param>
    /// <param name="args">An object whose properties supply values for the <c>{{name}}</c> placeholders.</param>
    /// <returns>The translated string with placeholders substituted.</returns>
    /// <exception cref="KeyNotFoundException">The key was not found and the missing-key behavior is <see cref="MissingKeyBehavior.Throw"/>.</exception>
    public static string Get(string key, object args)
    {
        string raw = Resolve(key, CurrentLocale);
        return Interpolate(raw, args);
    }

    /// <summary>
    /// Attempts to get a translated string for the current locale without applying
    /// fallback or missing-key behavior.
    /// </summary>
    /// <param name="key">The translation key.</param>
    /// <param name="translation">When this method returns <c>true</c>, the translated string; otherwise <c>null</c>.</param>
    /// <returns><c>true</c> if the key exists in the current locale; otherwise <c>false</c>.</returns>
    public static bool TryGet(string key, [NotNullWhen(true)] out string? translation)
    {
        s_lock.EnterReadLock();
        try
        {
            // Try current locale
            if (TryGetInternal(key, CurrentLocale, out translation))
                return true;
        }
        finally
        {
            s_lock.ExitReadLock();
        }
        return false;
    }

    /// <summary>
    /// Get a plural-aware translated string.
    /// The translation file should have sub-keys matching CLDR categories (zero, one, two, few, many, other).
    /// The count is available to the translation as the <c>{{count}}</c> placeholder.
    /// </summary>
    /// <param name="key">The base translation key; the plural category is appended as a sub-key.</param>
    /// <param name="count">The quantity used to select the plural category.</param>
    /// <returns>The translated string for the plural category of <paramref name="count"/>.</returns>
    /// <exception cref="KeyNotFoundException">The sub-key was not found and the missing-key behavior is <see cref="MissingKeyBehavior.Throw"/>.</exception>
    public static string GetPlural(string key, int count)
    {
        string raw = ResolvePlural(key, count);
        return Interpolate(raw, new { count });
    }

    /// <summary>
    /// Get a plural-aware translated string with additional interpolation args.
    /// The count is also available as the <c>{{count}}</c> placeholder and overrides any
    /// <c>count</c> property on <paramref name="args"/>.
    /// </summary>
    /// <param name="key">The base translation key; the plural category is appended as a sub-key.</param>
    /// <param name="count">The quantity used to select the plural category.</param>
    /// <param name="args">An object whose properties supply values for the <c>{{name}}</c> placeholders.</param>
    /// <returns>The translated string for the plural category of <paramref name="count"/>, with placeholders substituted.</returns>
    /// <exception cref="KeyNotFoundException">The sub-key was not found and the missing-key behavior is <see cref="MissingKeyBehavior.Throw"/>.</exception>
    public static string GetPlural(string key, int count, object args)
    {
        string raw = ResolvePlural(key, count);
        // Merge count into args via reflection
        Dictionary<string, string> dict = ObjectToDict(args);
        dict["count"] = count.ToString(CultureInfo.CurrentCulture);
        return Interpolate(raw, dict);
    }

    /// <summary>
    /// Get a gender-variant translated string.
    /// The translation file should have sub-keys: male, female, other.
    /// </summary>
    /// <param name="key">The base translation key; the gender suffix is appended as a sub-key.</param>
    /// <param name="gender">The gender used to select the variant. Any value other than male or female selects "other".</param>
    /// <returns>The translated string for the given gender.</returns>
    /// <exception cref="KeyNotFoundException">The sub-key was not found and the missing-key behavior is <see cref="MissingKeyBehavior.Throw"/>.</exception>
    public static string GetGender(string key, Gender gender)
    {
        string suffix = gender switch
        {
            Gender.Male => "male",
            Gender.Female => "female",
            _ => "other"
        };
        return Resolve($"{key}.{suffix}", CurrentLocale);
    }

    /// <summary>
    /// Get a gender-variant translated string with interpolation.
    /// </summary>
    /// <param name="key">The base translation key; the gender suffix is appended as a sub-key.</param>
    /// <param name="gender">The gender used to select the variant. Any value other than male or female selects "other".</param>
    /// <param name="args">An object whose properties supply values for the <c>{{name}}</c> placeholders.</param>
    /// <returns>The translated string for the given gender, with placeholders substituted.</returns>
    /// <exception cref="KeyNotFoundException">The sub-key was not found and the missing-key behavior is <see cref="MissingKeyBehavior.Throw"/>.</exception>
    public static string GetGender(string key, Gender gender, object args)
    {
        string suffix = gender switch
        {
            Gender.Male => "male",
            Gender.Female => "female",
            _ => "other"
        };
        string raw = Resolve($"{key}.{suffix}", CurrentLocale);
        return Interpolate(raw, args);
    }

    #endregion

    #region Internals

    [GeneratedRegex(@"\{\{(\w+)\}\}", RegexOptions.Compiled)]
    private static partial Regex GetInterpolationRegex();

    private static string ResolvePlural(string key, int count)
    {
        string locale = CurrentLocale;
        string category = PluralRules.GetCategory(locale, count);
        string fallbackCategory = PluralRules.GetCategory(s_fallbackLocale, count);
        string pluralKey = $"{key}.{category}";
        return Resolve(pluralKey, locale, category == fallbackCategory ? pluralKey : $"{key}.{fallbackCategory}");
    }

    private static string Resolve(string key, string locale) => Resolve(key, locale, key);

    // The fallback locale can need another key than the current one, as each language has its own plural categories.
    private static string Resolve(string key, string locale, string fallbackKey)
    {
        string? value = null;

        s_lock.EnterReadLock();
        try
        {
            // Try current locale
            if (TryGetInternal(key, locale, out value))
                return value;

            // Try fallback
            if (s_missingKeyBehavior == MissingKeyBehavior.ReturnFallback && locale != s_fallbackLocale)
                TryGetInternal(fallbackKey, s_fallbackLocale, out value);
        }
        finally
        {
            s_lock.ExitReadLock();
        }

        // Never call user-provided callbacks inside a lock.
        MissingKey?.Invoke(locale, key);

        if (value is not null)
            return value;
        if (s_missingKeyBehavior == MissingKeyBehavior.Throw)
            throw new KeyNotFoundException($"Localization key '{key}' not found for locale '{locale}'.");
        return key;
    }

    private static bool TryGetInternal(string key, string locale, [MaybeNullWhen(returnValue: false)] out string value)
    {
        if (!s_cache.TryGetValue(locale, out Dictionary<string, string>? translations))
        {
            value = null;
            return false;
        }
        return translations.TryGetValue(key, out value);
    }

    private static void LoadLocale(string locale)
    {
        if (s_cache.ContainsKey(locale)) return;

        var merged = new Dictionary<string, string>();
        foreach (ILocalizationProvider provider in s_providers)
        {
            if (!provider.SupportsLocale(locale)) continue;
            IReadOnlyDictionary<string, string> entries = provider.Load(locale);
            foreach (KeyValuePair<string, string> kvp in entries)
                merged[kvp.Key] = kvp.Value; // Later providers override earlier ones
        }
        s_cache[locale] = merged;
    }

    private static string Interpolate(string template, object args)
    {
        if (args is Dictionary<string, string> dict)
            return Interpolate(template, dict);

        return Interpolate(template, ObjectToDict(args));
    }

    private static string Interpolate(string template, Dictionary<string, string> values)
    {
        return GetInterpolationRegex().Replace(template, match =>
        {
            string name = match.Groups[1].Value;
            return values.TryGetValue(name, out string? val) ? val : match.Value;
        });
    }

    private static Dictionary<string, string> ObjectToDict(object obj)
    {
        var dict = new Dictionary<string, string>();
        foreach (PropertyInfo prop in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            object? val = prop.GetValue(obj);
            if (val != null)
                dict[prop.Name] = val.ToString()!;
        }
        return dict;
    }

    private static void OnProviderTranslationsChanged(object? sender, EventArgs e)
    {
        // Because of the way FileSystemWatcher works, this method may be called multiple times in quick succession.
        // Additionally, it may not be safe to reload the translations yet.
        // By triggering a timer, we "debounce" the file system event and additionally we ensure that loading is done
        // off the file system watcher thread.
        s_retryCount = 0;
        s_timer.Change(InitialDelayInMs, Timeout.Infinite);
    }

    // The timer lives as long as the process, so it must not hold what the first caller of Loc had around.
    private static Timer CreateReloadTimer()
    {
        Timer timer = null!;
        WithoutExecutionContext.Run(() => timer = new Timer(OnTimerElapsed, null, Timeout.Infinite, Timeout.Infinite));
        return timer;
    }

    private static void OnTimerElapsed(object? state)
    {
        try
        {
            Reload();
        }
        catch (Exception)
        {
            // If hot-reload fails, try again later.
            if (Interlocked.Increment(ref s_retryCount) <= MaxRetryCount)
                s_timer.Change(RetryDelayInMs, Timeout.Infinite);
        }
    }

    #endregion

    #region Scoped Locale

    private sealed class LocaleScope : IDisposable
    {
        private readonly string? _previous;

        public LocaleScope(string locale)
        {
            _previous = s_scopedLocale.Value;
            s_scopedLocale.Value = locale;
        }

        public void Dispose() => s_scopedLocale.Value = _previous;
    }

    #endregion
}

/// <summary>
/// Fluent configuration builder for Loc.Configure().
/// </summary>
public class LocConfig
{
    internal List<ILocalizationProvider> Providers { get; } = [];
    internal string? Fallback { get; private set; }
    internal string? InitialLocale { get; private set; }
    internal MissingKeyBehavior MissingBehavior { get; private set; } = MissingKeyBehavior.ReturnFallback;

    public LocConfig SetFallbackLocale(string locale) { Fallback = locale; return this; }
    public LocConfig SetLocale(string locale) { InitialLocale = locale; return this; }
    public LocConfig AddProvider(ILocalizationProvider provider) { Providers.Add(provider); return this; }
    public LocConfig OnMissingKey(MissingKeyBehavior behavior) { MissingBehavior = behavior; return this; }
}
