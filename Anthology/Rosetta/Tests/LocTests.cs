// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Rosetta.Tests;

public class LocTests
{
    private static string LocalizationPath => Path.Combine(AppContext.BaseDirectory, "Localization", "{locale}.json");

    private sealed class ContextProbeProvider : ILocalizationProvider
    {
        public readonly ManualResetEventSlim Reloaded = new();
        public ExecutionContext? Seen;
        private bool _changed;

        public event EventHandler? Changed;

        public bool SupportsLocale(string locale) => true;

        public IReadOnlyDictionary<string, string> Load(string locale)
        {
            if (_changed)
            {
                Seen = ExecutionContext.Capture();
                Reloaded.Set();
            }
            return new Dictionary<string, string>();
        }

        public void RaiseChanged()
        {
            _changed = true;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    // The reload timer lives as long as the process, so whatever it copied from the thread that first touched
    // Loc would never be freed.
    [Fact]
    public void TheReloadTimer_RunsWithoutTheExecutionContextOfTheThreadThatFirstUsedLoc()
    {
        AsyncLocal<object?> local = new() { Value = new object() };
        ContextProbeProvider provider = new();
        Loc.Configure(cfg => cfg.SetFallbackLocale("en").AddProvider(provider).SetLocale("en"));

        ExecutionContext? none = null;
        Thread bare = new(() => none = ExecutionContext.Capture());
        bare.UnsafeStart();
        bare.Join();

        provider.RaiseChanged();
        Assert.True(provider.Reloaded.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "the reload never ran");
        local.Value = null;
        Assert.Same(none, provider.Seen);
    }

    private void ConfigureEnglish(MissingKeyBehavior behavior = MissingKeyBehavior.ReturnFallback)
    {
        Loc.Configure(cfg => cfg
            .SetFallbackLocale("en")
            .AddProvider(new JsonFileProvider(LocalizationPath))
            .SetLocale("en")
            .OnMissingKey(behavior)
        );
    }

    private void ConfigureFrench()
    {
        Loc.Configure(cfg => cfg
            .SetFallbackLocale("en")
            .AddProvider(new JsonFileProvider(LocalizationPath))
            .SetLocale("fr")
        );
    }

    [Fact]
    public void Get_ReturnsTranslatedString()
    {
        ConfigureEnglish();
        Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));
        Assert.Equal("Cancel", Loc.Get("ui.button.cancel"));
    }

    [Fact]
    public void Get_WithLocaleSwitch_ReturnsCorrectTranslation()
    {
        ConfigureFrench();
        Assert.Equal("Confirmer", Loc.Get("ui.button.confirm"));
        Assert.Equal("Annuler", Loc.Get("ui.button.cancel"));
    }

    [Fact]
    public void Get_WithInterpolation_ReplacesPlaceholders()
    {
        ConfigureEnglish();
        var result = Loc.Get("player.killed", new { name = "Zara", count = 3 });
        Assert.Equal("Zara defeated 3 enemies", result);
    }

    [Fact]
    public void Get_WithInterpolation_SinglePlaceholder()
    {
        ConfigureEnglish();
        var result = Loc.Get("player.greeting", new { name = "Alice" });
        Assert.Equal("Hello, Alice!", result);
    }

    [Fact]
    public void Get_WithInterpolation_MissingPlaceholderLeft_Untouched()
    {
        ConfigureEnglish();
        // Only provide 'name', not 'count'
        var result = Loc.Get("player.killed", new { name = "Zara" });
        Assert.Equal("Zara defeated {{count}} enemies", result);
    }

    [Fact]
    public void GetPlural_English_One()
    {
        ConfigureEnglish();
        Assert.Equal("1 item", Loc.GetPlural("item.collected", count: 1));
    }

    [Fact]
    public void GetPlural_English_Other()
    {
        ConfigureEnglish();
        Assert.Equal("7 items", Loc.GetPlural("item.collected", count: 7));
    }

    [Fact]
    public void GetPlural_English_Zero()
    {
        ConfigureEnglish();
        Assert.Equal("0 items", Loc.GetPlural("item.collected", count: 0));
    }

    [Fact]
    public void GetPlural_WithExtraArgs()
    {
        ConfigureEnglish();
        var result = Loc.GetPlural("enemy.remaining", count: 3, new { zone = "Northgate" });
        Assert.Equal("3 enemies remain in Northgate", result);
    }

    [Fact]
    public void GetPlural_French_ZeroIsSingular()
    {
        ConfigureFrench();
        // French: 0 and 1 use "one" category
        Assert.Equal("0 objet", Loc.GetPlural("item.collected", count: 0));
        Assert.Equal("1 objet", Loc.GetPlural("item.collected", count: 1));
        Assert.Equal("5 objets", Loc.GetPlural("item.collected", count: 5));
    }

    [Theory]
    [InlineData(1, "1 item")]
    [InlineData(2, "2 items")] // "few" in Russian
    [InlineData(5, "5 items")] // "many" in Russian
    [InlineData(21, "21 items")] // "one" in Russian
    public void GetPlural_MissingKey_UsesThePluralFormOfTheFallbackLocale(int count, string expected)
    {
        ConfigureEnglish();
        using (Loc.BeginScope("ru")) // Has no translations
        {
            Assert.Equal(expected, Loc.GetPlural("item.collected", count));
            Assert.Equal(expected, Loc.GetPlural("item.collected", count, new { unused = 0 }));
        }
    }

    [Fact]
    public void GetGender_Male()
    {
        ConfigureEnglish();
        Assert.Equal("He nods at you.", Loc.GetGender("npc.greeting", Gender.Male));
    }

    [Fact]
    public void GetGender_Female()
    {
        ConfigureEnglish();
        Assert.Equal("She smiles at you.", Loc.GetGender("npc.greeting", Gender.Female));
    }

    [Fact]
    public void GetGender_Other()
    {
        ConfigureEnglish();
        Assert.Equal("They glance over.", Loc.GetGender("npc.greeting", Gender.Other));
    }

    [Fact]
    public void GetGender_French()
    {
        ConfigureFrench();
        Assert.Equal("Elle vous sourit.", Loc.GetGender("npc.greeting", Gender.Female));
    }

    [Fact]
    public void SetLocale_ChangesCurrentLocale()
    {
        ConfigureEnglish();
        Assert.Equal("en", Loc.CurrentLocale);
        Loc.SetLocale("fr");
        Assert.Equal("fr", Loc.CurrentLocale);
        Assert.Equal("Confirmer", Loc.Get("ui.button.confirm"));
    }

    [Fact]
    public void SetLocale_FiresLocaleChangedEvent()
    {
        ConfigureEnglish();
        string? oldLocale = null, newLocale = null;
        Loc.LocaleChanged += (o, n) => { oldLocale = o; newLocale = n; };
        Loc.SetLocale("fr");
        Assert.Equal("en", oldLocale);
        Assert.Equal("fr", newLocale);
    }

    [Fact]
    public void SetLocale_SameLocale_DoesNotFireEvent()
    {
        ConfigureEnglish();
        bool fired = false;
        Loc.LocaleChanged += (_, _) => fired = true;
        Loc.SetLocale("en");
        Assert.False(fired);
    }

    [Fact]
    public void MissingKey_ReturnFallback_TriesFallbackLocale()
    {
        ConfigureFrench();
        // "only.in.english" exists in en but not fr
        Assert.Equal("English only", Loc.Get("only.in.english"));
    }

    [Fact]
    public void MissingKey_ReturnKey_ReturnsKeyString()
    {
        ConfigureEnglish(MissingKeyBehavior.ReturnKey);
        Assert.Equal("nonexistent.key", Loc.Get("nonexistent.key"));
    }

    [Fact]
    public void MissingKey_Throw_ThrowsException()
    {
        ConfigureEnglish(MissingKeyBehavior.Throw);
        Assert.Throws<KeyNotFoundException>(() => Loc.Get("nonexistent.key"));
    }

    [Fact]
    public void MissingKey_SuccessDoesNotFireEvent()
    {
        ConfigureEnglish(MissingKeyBehavior.ReturnKey);
        string? missingLocale = null, missingKey = null;
        Loc.MissingKey += (l, k) => { missingLocale = l; missingKey = k; };
        Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));
        Assert.Null(missingLocale);
        Assert.Null(missingKey);
    }

    [Fact]
    public void MissingKey_ReturnKeyFiresEvent()
    {
        ConfigureEnglish(MissingKeyBehavior.ReturnKey);
        string? missingLocale = null, missingKey = null;
        Loc.MissingKey += (l, k) => { missingLocale = l; missingKey = k; };
        Loc.Get("nonexistent.key");
        Assert.Equal("en", missingLocale);
        Assert.Equal("nonexistent.key", missingKey);
    }

    [Fact]
    public void MissingKey_ReturnFallbackFiresEvent()
    {
        ConfigureFrench();
        string? missingLocale = null, missingKey = null;
        Loc.MissingKey += (l, k) => { missingLocale = l; missingKey = k; };

        // "only.in.english" exists in en but not fr
        Assert.Equal("English only", Loc.Get("only.in.english"));

        Assert.Equal("fr", missingLocale);
        Assert.Equal("only.in.english", missingKey);
    }

    [Fact]
    public void BeginScope_OverridesLocaleTemporarily()
    {
        ConfigureEnglish();
        Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));

        using (Loc.BeginScope("de"))
        {
            Assert.Equal("de", Loc.CurrentLocale);
            Assert.Equal("Bestätigen", Loc.Get("ui.button.confirm"));
        }

        Assert.Equal("en", Loc.CurrentLocale);
        Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));
    }

    [Fact]
    public void BeginScope_NestedScopes()
    {
        ConfigureEnglish();

        using (Loc.BeginScope("fr"))
        {
            Assert.Equal("Confirmer", Loc.Get("ui.button.confirm"));

            using (Loc.BeginScope("de"))
            {
                Assert.Equal("Bestätigen", Loc.Get("ui.button.confirm"));
            }

            Assert.Equal("Confirmer", Loc.Get("ui.button.confirm"));
        }

        Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));
    }

    // A thread static scope stayed on the thread the scope began on, and was missing from the code it covered
    // once that code continued on another thread.
    [Fact]
    public async Task BeginScope_FollowsTheCodeOntoOtherThreads()
    {
        ConfigureEnglish();

        using (Loc.BeginScope("de"))
        {
            Assert.Equal("de", await Task.Run(() => Loc.CurrentLocale));
            Assert.Equal("Bestätigen", await Task.Run(() => Loc.Get("ui.button.confirm")));
        }

        Assert.Equal("en", Loc.CurrentLocale);
    }

    private sealed class LookupWhileLoadingProvider : ILocalizationProvider
    {
        public event EventHandler? Changed { add { } remove { } }

        public bool SupportsLocale(string locale) => true;

        public IReadOnlyDictionary<string, string> Load(string locale)
        {
            // Providers load under Loc's write lock; looking a key up from here used to throw LockRecursionException.
            _ = Loc.Get("anything");
            return new Dictionary<string, string> { ["greeting"] = "hello " + locale };
        }
    }

    [Fact]
    public void Provider_CanLookUpATranslationWhileItLoads()
    {
        Loc.Configure(cfg => cfg.SetFallbackLocale("en").AddProvider(new LookupWhileLoadingProvider()).SetLocale("en"));

        Assert.Equal("hello en", Loc.Get("greeting"));
        Loc.SetLocale("fr");
        Assert.Equal("hello fr", Loc.Get("greeting"));
    }

    [Fact]
    public void Reload_ClearsAndReloadsCache()
    {
        ConfigureEnglish();
        Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));
        // Reload should not break anything
        Loc.Reload();
        Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));
    }

    [Fact]
    public void Configure_CanBeCalledMultipleTimes()
    {
        ConfigureEnglish();
        Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));

        // Reconfigure with French
        ConfigureFrench();
        Assert.Equal("Confirmer", Loc.Get("ui.button.confirm"));
    }

    [Fact]
    public void Get_SupportsHotReload()
    {
        // Create a temporary JSON localization file.
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
            {
                "ui.button.confirm": "Confirm",
                "ui.button.cancel": "Cancel"
            }
            """);

            // Check it loads as expected.
            Loc.Configure(cfg => cfg
                .AddProvider(new JsonFileProvider(path))
                .SetLocale("en")
            );
            Assert.Equal("Confirm", Loc.Get("ui.button.confirm"));

            // Now modify the file.
            File.WriteAllText(path, """
            {
                "ui.button.confirm": "Confirmed",
                "ui.button.cancel": "Cancel"
            }
            """);

            // Wait a while.
            Thread.Sleep(500);

            // The string should have updated.
            Assert.Equal("Confirmed", Loc.Get("ui.button.confirm"));
        }
        finally
        {
            // Delete the temporary file.
            File.Delete(path);
        }
    }
}
