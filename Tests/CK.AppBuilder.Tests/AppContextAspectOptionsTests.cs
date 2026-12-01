using CK.Core;
using CK.Setup;
using CK.TypeSet;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using static CK.Testing.MonitorTestHelper;

namespace CK.AppBuilder.Tests;

[AppContextAspect( "Test", TypeActivation.Optional )]
public sealed class TestContextAspect : IAppContextAspectApply
{
    public static TestContextAspect? Last;

    public TestContextAspect( IConfiguration? configuration, IReadOnlyList<IAppContextAspectOption<TestContextAspect>> options )
    {
        Configuration = configuration;
        Options = options;
        Last = this;
    }

    public IConfiguration? Configuration { get; }

    public IReadOnlyList<IAppContextAspectOption<TestContextAspect>> Options { get; }

    public bool Apply( IActivityMonitor monitor, AppBuilderContext context, IReadOnlyList<AppConfiguration> apps ) => true;
}

// Enabled unless the aspect's section says false.
[AppContextAspectOption( "Header", TypeActivation.ByDefault )]
public sealed class HeaderAspectOption : IAppContextAspectOption<TestContextAspect>
{
}

// Enabled only when the aspect's section says so; it comes before Header (an optional relation orders, it doesn't require).
// Requires the "Modeled" AppContext aspect (outside the options of its owner: "only with it").
[AppContextAspectOption( "Linked", TypeActivation.ByDefault ), Requires<ModeledContextAspect>]
public sealed class LinkedAspectOption : IAppContextAspectOption<TestContextAspect>
{
}

[AppContextAspectOption( "Main", TypeActivation.Optional )]
[OptionalRequiredBy<HeaderAspectOption>]
public sealed class MainAspectOption : IAppContextAspectOption<TestContextAspect>
{
    public MainAspectOption( IConfiguration? configuration )
    {
        Level = configuration?["Level"];
    }

    public string? Level { get; }
}

/// <summary>
/// The model of the "Modeled" aspect.
/// </summary>
public sealed class ModeledAspectConfiguration : IConfigurationModel
{
    public required int Level { get; init; }

    public string Label { get; init; } = "none";
}

[AppContextAspect( "Modeled", TypeActivation.Optional )]
public sealed class ModeledContextAspect : IAppContextAspectApply
{
    public static ModeledContextAspect? Last;

    public ModeledContextAspect( ModeledAspectConfiguration configuration )
    {
        Configuration = configuration;
        Last = this;
    }

    public ModeledAspectConfiguration Configuration { get; }

    public bool Apply( IActivityMonitor monitor, AppBuilderContext context, IReadOnlyList<AppConfiguration> apps ) => true;
}

[TestFixture]
public class AppContextAspectOptionsTests
{
    static AppBuilderContext? Run( string aspects )
    {
        var engine = new EngineConfiguration();
        foreach( var t in new[] { typeof( TestContextAspect ), typeof( HeaderAspectOption ), typeof( MainAspectOption ), typeof( ModeledContextAspect ), typeof( LinkedAspectOption ) } ) engine.FirstBinPath.Types.Add( t );
        var sets = BinPathTypeGroup.Run( TestHelper.Monitor, engine ).ShouldNotBeNull();
        sets.Success.ShouldBeTrue();
        var section = ImmutableConfigurationSection.CreateFromJson( "ckonf:Apps", "Sample", "{}" );
        var root = ImmutableConfigurationSection.CreateFromJson( "ckonf", $$"""{ "Aspects": {{aspects}} }""" );
        var context = new AppBuilderContext( engine,
                                             [new AppConfiguration( "Sample", TestHelper.TestProjectFolder, TestHelper.TestProjectFolder, section, engine.FirstBinPath )],
                                             new AppAspects( root.TryGetSection( "Aspects" ) ) );
        TestContextAspect.Last = null;
        ModeledContextAspect.Last = null;
        return AppContextAspects.Run( TestHelper.Monitor, context, sets ) ? context : null;
    }

    [Test]
    public void the_options_of_an_aspect_are_selected_ordered_and_given_to_its_constructor()
    {
        Run( """{ "Test": true }""" ).ShouldNotBeNull();
        TestContextAspect.Last.ShouldNotBeNull().Options.Select( o => o.GetType() ).ShouldBe( [typeof( HeaderAspectOption )] );

        // Main comes before Header.
        Run( """{ "Test": { "Main": { "Level": "3" } } }""" ).ShouldNotBeNull();
        var options = TestContextAspect.Last.ShouldNotBeNull().Options;
        options.Select( o => o.GetType() ).ShouldBe( [typeof( MainAspectOption ), typeof( HeaderAspectOption )] );
        ((MainAspectOption)options[0]).Level.ShouldBe( "3" );
        TestContextAspect.Last.Configuration.ShouldNotBeNull();

        Run( """{ "Test": { "Main": true, "Header": false } }""" ).ShouldNotBeNull();
        TestContextAspect.Last.ShouldNotBeNull().Options.Select( o => o.GetType() ).ShouldBe( [typeof( MainAspectOption )] );

        // The aspect is optional: without its key, it is not created.
        Run( "{}" ).ShouldNotBeNull();
        TestContextAspect.Last.ShouldBeNull();
    }

    [Test]
    public void an_option_can_require_an_aspect()
    {
        // Modeled is present: Linked (enabled by default) is enabled.
        Run( """{ "Test": true, "Modeled": { "Level": 1 } }""" ).ShouldNotBeNull();
        TestContextAspect.Last.ShouldNotBeNull().Options.Select( o => o.GetType() ).ShouldBe( [typeof( HeaderAspectOption ), typeof( LinkedAspectOption )], ignoreOrder: true );

        // Modeled is absent: Linked is disabled with it, or an error when it is explicit.
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            Run( """{ "Test": true }""" ).ShouldNotBeNull();
            TestContextAspect.Last.ShouldNotBeNull().Options.Select( o => o.GetType() ).ShouldBe( [typeof( HeaderAspectOption )] );
            texts.ShouldContain( "The option 'Linked' (enabled by default) is disabled: it requires the AppContext aspect 'Modeled' that is disabled." );
        }
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            Run( """{ "Test": { "Linked": true } }""" ).ShouldBeNull();
            texts.ShouldContain( "The option 'Linked' requires the AppContext aspect 'Modeled' that is disabled." );
        }
    }

    [Test]
    public void an_invalid_option_value_is_an_error()
    {
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            Run( """{ "Test": { "Main": "yes" } }""" ).ShouldBeNull();
            texts.ShouldContain( t => t.Contains( "Invalid option", StringComparison.Ordinal ) && t.Contains( "Main", StringComparison.Ordinal ) );
        }
    }

    [Test]
    public void the_model_of_an_aspect_is_read_and_given_to_its_constructor()
    {
        var context = Run( """{ "Modeled": { "Level": 3 } }""" ).ShouldNotBeNull();
        var c = ModeledContextAspect.Last.ShouldNotBeNull().Configuration;
        c.Level.ShouldBe( 3 );
        c.Label.ShouldBe( "none" );
        // The architecture of the host describes the aspect: its package, its model (the defaults marked).
        var (title, markdown) = context.Apps[0].Architecture.ShouldHaveSingleItem();
        title.ShouldBe( "The aspects" );
        markdown.ReplaceLineEndings( "\n" ).ShouldContain( "### AppContext aspect `Modeled`\n\nPackage: `CK.AppBuilder.Tests`\n\n| Key | Value |\n|---|---|\n| Level | `3` |\n| Label | `none` *(default)* |\n" );

        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            Run( """{ "Modeled": { "Label": "x", "Nope": 1 } }""" ).ShouldBeNull();
            texts.ShouldContain( t => t.Contains( "is required", StringComparison.Ordinal ) && t.Contains( "Level", StringComparison.Ordinal ) );
            texts.ShouldContain( t => t.Contains( "Unknown key", StringComparison.Ordinal ) && t.Contains( "Nope", StringComparison.Ordinal ) );
        }
    }
}
