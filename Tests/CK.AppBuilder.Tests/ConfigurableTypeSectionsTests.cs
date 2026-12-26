using CK.Core;
using CK.Setup;
using CK.TypeSet;
using NUnit.Framework;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static CK.Testing.MonitorTestHelper;

namespace CK.AppBuilder.Tests;

[ConfigurableRealObject( "Db" )]
public class AppDbServer : IConfigurableRealObject
{
    // A secret: its type says it.
    public ConfigurationSecretValue? ConnectionString { get; init; }

    [Compile]
    public string Mode { get; init; } = "Default";
}

public class PooledAppDbServer : AppDbServer
{
    public int Pool { get; init; } = 10;
}

public class OtherAppDbServer : AppDbServer
{
}

/// <summary>
/// A configurable singleton: its own model, with a value of each level, a secret, a value per deployment and a nested
/// model.
/// </summary>
[ConfigurableSingleton( "Runner" )]
public class RunnerSettings : IConfigurableSingletonAutoService
{
    [Compile]
    public IReadOnlyList<string> Cultures { get; init; } = [];

    public int Delay { get; init; }

    [Run]
    public int RunnerCount { get; set; } = 1;

    public ConfigurationSecretValue? ApiKey { get; init; }

    [ConfigurationPerDeployment]
    public string? PublicUrl { get; init; }

    public RunnerOptions Options { get; init; } = new RunnerOptions();

    public virtual void Validate( IConfigurationValidationContext context )
    {
        if( Delay < 0 ) context.Error( $"'{context.Path}:Delay' is negative." );
    }
}

public sealed class RunnerOptions : IConfigurationModel
{
    [Compile]
    public int Port { get; init; } = 80;

    [Compile]
    [ConfigurationBuildOutput]
    public string? Computed { get; init; }

    [Run]
    public TimeSpan Timeout { get; set; }
}

public class FastRunnerSettings : RunnerSettings
{
    public bool Fast { get; init; }
}

/// <summary>
/// An invalid run value: an init setter.
/// </summary>
[ConfigurableSingleton( "BadRun" )]
public class BadRunSettings : IConfigurableSingletonAutoService
{
    [Run]
    public int Count { get; init; }
}

[TestFixture]
public class ConfigurableTypeSectionsTests
{
    // A solution with a "Backs.Builder" and the projects of the Apps "$Back1", "$Back2" and "$Back3", whose type sets are
    // the given types. The "ckonf.jsonc" has the given root keys (the real objects) and the given content of "$Back1".
    static (AppContextConfiguration App, BinPathTypeGroup.Result Sets) Load( string rootKeys, Type[] back1, Type[] back2, Type[] back3, string back1Keys = "" )
    {
        NormalizedPath root = Path.Combine( Path.GetTempPath(), "CK.AppBuilder.Tests", Guid.NewGuid().ToString( "N" ) );
        Directory.CreateDirectory( root );
        File.WriteAllText( root.AppendPart( "Sample.slnx" ), "<Solution />" );
        var builder = root.AppendPart( "Backs.Builder" );
        Directory.CreateDirectory( builder );
        File.WriteAllText( builder.AppendPart( "ckonf.jsonc" ), $$"""
            {
              {{rootKeys}}
              "Apps": { "$Back1": { {{back1Keys.TrimStart().TrimStart( ',' )}} }, "$Back2": {}, "$Back3": {} }
            }
            """ );
        foreach( var a in new[] { "Back1", "Back2", "Back3" } )
        {
            // An App without types discovers its (empty) bin folder.
            Directory.CreateDirectory( root.AppendPart( $"{a}.App" ).Combine( "bin/Debug/net10.0" ) );
            Directory.CreateDirectory( root.AppendPart( $"{a}.Host" ) );
        }
        var app = AppContextConfiguration.Load( TestHelper.Monitor, builder, "bin/Debug/net10.0", null, out var engine ).ShouldNotBeNull();
        foreach( var (name, types) in new[] { ("Back1", back1), ("Back2", back2), ("Back3", back3) } )
        {
            var b = engine.ShouldNotBeNull().BinPaths.Single( b => b.Name == name );
            foreach( var t in types ) b.Types.Add( t );
        }
        var sets = BinPathTypeGroup.Run( TestHelper.Monitor, engine! ).ShouldNotBeNull();
        sets.Success.ShouldBeTrue();
        return (app, sets);
    }

    static ImmutableConfigurationSection ReadAppSettings( AppConfiguration a )
        => ImmutableConfigurationSection.CreateFromJson( "appsettings", File.ReadAllText( a.HostProjectPath.AppendPart( "appsettings.json" ) ) );

    [Test]
    public void each_App_receives_the_keys_of_its_most_specialized_type()
    {
        var (app, sets) = Load( """
            "Db": {
              "ConnectionString": "Server=.;Database=Db",
              "Mode": "Fast",
              "Pool": 20
            },
            """, [typeof( AppDbServer )], [typeof( AppDbServer ), typeof( PooledAppDbServer )], [] );
        ConfigurableTypeSections.Run( TestHelper.Monitor, app, sets ).ShouldBeTrue();
        var (back1, back2, back3) = (app.Apps[0], app.Apps[1], app.Apps[2]);

        // The section is validated with the most specialized type of the AppContext ("Pool" is a key), each App receives
        // the keys of its own type, at its root.
        back1.Configuration["Db:ConnectionString"].ShouldBe( "Server=.;Database=Db" );
        back1.Configuration["Db:Pool"].ShouldBeNull();
        back2.Configuration["Db:Pool"].ShouldBe( "20" );
        back3.Configuration.TryGetSection( "Db" ).ShouldBeNull();

        // Read at start, the Compile values burnt, the secrets declared, described in the architecture.
        back1.ConfigurableTypeKeys.ShouldBe( ["Db"] );
        back1.InitSections.ShouldContain( "Db" );
        back1.CompileValues.ShouldBe( ["Db:Mode"] );
        back1.SecretKeys.ShouldBe( ["Db:ConnectionString"] );
        back1.Architecture.ShouldHaveSingleItem().Title.ShouldBe( "The real objects" );
        back1.Architecture[0].Markdown.ShouldContain( "### Real object `Db`" );
        back1.Architecture[0].Markdown.ShouldNotContain( "Database=Db" );
        back3.ConfigurableTypeKeys.ShouldBeEmpty();
        back3.InitSections.ShouldBeEmpty();
        back3.Architecture.ShouldBeEmpty();
    }

    [Test]
    public void the_leaves_of_the_Apps_are_on_one_chain()
    {
        var (app, sets) = Load( "", [typeof( AppDbServer ), typeof( OtherAppDbServer )], [typeof( AppDbServer ), typeof( PooledAppDbServer )], [] );
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            ConfigurableTypeSections.Run( TestHelper.Monitor, app, sets ).ShouldBeFalse();
            texts.ShouldContain( t => t.Contains( "has 2 most specialized types" ) );
        }
    }

    [TestCase( """ "Unknown": {}, """, "Unknown key 'Unknown' at the root of the AppContext" )]
    [TestCase( """ "Db": false, """, "The real object 'Db' can't be false." )]
    [TestCase( """ "Db": { "Pool": 3 }, """, "Unknown key" )]
    public void an_invalid_section_of_a_real_object_is_an_error( string rootKeys, string expected )
    {
        // No App holds the specialization: "Pool" is not a key.
        var (app, sets) = Load( rootKeys, [typeof( AppDbServer )], [typeof( AppDbServer )], [] );
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            ConfigurableTypeSections.Run( TestHelper.Monitor, app, sets ).ShouldBeFalse();
            texts.ShouldContain( t => t.Contains( expected ), $"Expected: {expected}" );
        }
    }

    [Test]
    public void the_section_of_a_singleton_is_declared_from_its_model()
    {
        var (app, sets) = Load( "", [typeof( RunnerSettings ), typeof( FastRunnerSettings )], [typeof( RunnerSettings )], [], back1Keys: """
            , "Runner": {
                "Cultures": "fr, en",
                "Delay": 3,
                "Fast": true,
                "ApiKey": { "$SECRET": "Runner:ApiKey" },
                "Options": { "Port": 8080, "Timeout": "00:00:05" }
              },
              "Logging": { "LogLevel": { "Default": "Warning" } }
            """ );
        ConfigurableTypeSections.Run( TestHelper.Monitor, app, sets ).ShouldBeTrue();
        var (back1, back2, back3) = (app.Apps[0], app.Apps[1], app.Apps[2]);

        // The section of a singleton is the root key of its name: read at start.
        back1.ConfigurableTypeKeys.ShouldBe( ["Runner"] );
        back1.InitSections.ShouldBe( ["Runner"] );
        // The Compile values that the section writes are burnt, in its nested models too.
        back1.CompileValues.Order().ShouldBe( ["Runner:Cultures", "Runner:Options:Port"] );
        // The secrets, the values per deployment and the run values come from the description of the model.
        back1.SecretKeys.ShouldBe( ["Runner:ApiKey"] );
        back1.PerDeploymentKeys.ShouldBe( ["Runner:PublicUrl"] );
        back1.RunValues.Order().ShouldBe( ["Runner:Options:Timeout", "Runner:RunnerCount"] );
        // The model is the most specialized type of the App: "Fast" is a key in $Back1.
        var architecture = back1.Architecture.ShouldHaveSingleItem();
        architecture.Title.ShouldBe( "The singletons" );
        architecture.Markdown.ShouldContain( "### Singleton `Runner`" );
        architecture.Markdown.ShouldContain( "FastRunnerSettings" );
        architecture.Markdown.ShouldContain( "| Fast | `true` |" );

        // An App that holds the singleton without a section: its defaults, the same declarations.
        back2.ConfigurableTypeKeys.ShouldBe( ["Runner"] );
        back2.InitSections.ShouldBe( ["Runner"] );
        back2.CompileValues.ShouldBeEmpty();
        back2.RunValues.Order().ShouldBe( ["Runner:Options:Timeout", "Runner:RunnerCount"] );
        back2.Architecture.ShouldHaveSingleItem().Markdown.ShouldContain( "| RunnerCount | `1` *(default)* |" );
        back3.ConfigurableTypeKeys.ShouldBeEmpty();

        // The host: the burnt values are not written, the root keys that the App doesn't own are projected as they are
        // and listed in the architecture.
        app.WriteProjections( TestHelper.Monitor ).ShouldBeTrue();
        app.WriteArchitecture( TestHelper.Monitor ).ShouldBeTrue();
        var projected = ReadAppSettings( back1 );
        projected.GetChildren().Select( c => c.Key ).ShouldBe( ["Runner", "Logging"] );
        projected["Runner:Cultures"].ShouldBeNull();
        projected["Runner:Options:Port"].ShouldBeNull();
        projected["Runner:Delay"].ShouldBe( "3" );
        projected["Runner:Options:Timeout"].ShouldBe( "00:00:05" );
        var text = File.ReadAllText( back1.HostProjectPath.AppendPart( AppContextConfiguration.ArchitectureFileName ) );
        text.ShouldContain( "## The other root keys" );
        text.ShouldContain( "`Logging`" );
        // No section: nothing is written for the singleton.
        ReadAppSettings( back2 ).TryGetSection( "Runner" ).ShouldBeNull();
    }

    [TestCase( """, "Runner": false """, "The singleton 'Runner' can't be false." )]
    [TestCase( """, "Runner": { "Unknown": 1 } """, "Unknown" )]
    [TestCase( """, "Runner": { "Delay": -1 } """, "'ckonf:Apps:$Back1:Runner:Delay' is negative." )]
    [TestCase( """, "Runner": { "Fast": true } """, "Fast" )]
    [TestCase( """, "Runner": { "Options": { "Computed": "x" } } """, "'ckonf:Apps:$Back1:Runner:Options:Computed' is written by the build" )]
    public void an_invalid_section_of_a_singleton_is_an_error( string back1Keys, string expected )
    {
        // $Back1 doesn't hold the specialization: "Fast" is not a key.
        var (app, sets) = Load( "", [typeof( RunnerSettings )], [], [], back1Keys );
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            ConfigurableTypeSections.Run( TestHelper.Monitor, app, sets ).ShouldBeFalse();
            texts.ShouldContain( t => t.Contains( expected ), $"Expected: {expected}" );
        }
    }

    [Test]
    public void an_invalid_run_value_is_an_error()
    {
        var (app, sets) = Load( "", [typeof( BadRunSettings )], [], [] );
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            ConfigurableTypeSections.Run( TestHelper.Monitor, app, sets ).ShouldBeFalse();
            texts.ShouldContain( t => t.Contains( "BadRunSettings.Count' must have a public getter and a public setter (set, not init)" ) );
        }
    }

    [Test]
    public void a_real_object_and_a_singleton_live_together_in_an_App()
    {
        var (app, sets) = Load( """
            "Db": { "ConnectionString": "Server=.;Database=Db", "Mode": "Fast" },
            """, [typeof( AppDbServer ), typeof( RunnerSettings )], [typeof( AppDbServer )], [], back1Keys: """, "Runner": { "Delay": 3 } """ );
        ConfigurableTypeSections.Run( TestHelper.Monitor, app, sets ).ShouldBeTrue();
        var back1 = app.Apps[0];
        back1.ConfigurableTypeKeys.Order().ShouldBe( ["Db", "Runner"] );
        back1.InitSections.Order().ShouldBe( ["Db", "Runner"] );
        back1.Architecture.Select( a => a.Title ).ShouldBe( ["The real objects", "The singletons"] );
        app.WriteProjections( TestHelper.Monitor ).ShouldBeTrue();
        // The host reads each section at the root key of its name.
        var projected = ReadAppSettings( back1 );
        projected["Db:ConnectionString"].ShouldBe( "Server=.;Database=Db" );
        projected["Db:Mode"].ShouldBeNull( "Burnt." );
        projected["Runner:Delay"].ShouldBe( "3" );
    }
}
