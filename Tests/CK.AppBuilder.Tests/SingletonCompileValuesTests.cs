using CK.Core;
using CK.Setup;
using NUnit.Framework;
using Shouldly;
using System.Collections.Generic;
using static CK.Testing.MonitorTestHelper;

namespace CK.AppBuilder.Tests;

/// <summary>
/// A singleton that is its own model.
/// </summary>
[ConfigurationSection( "SelfConfigured" )]
public sealed class SelfConfiguredSingleton : IConfigurationModel
{
    [Compile]
    public IReadOnlyList<string> Cultures { get; init; } = [];

    public int Delay { get; init; }
}

[TestFixture]
public class SingletonCompileValuesTests
{
    static AppConfiguration CreateApp( string json )
    {
        var engine = new EngineConfiguration();
        var section = ImmutableConfigurationSection.CreateFromJson( "ckonf:App", json );
        return new AppConfiguration( "$Sample", TestHelper.TestProjectFolder, TestHelper.TestProjectFolder, section, engine.FirstBinPath );
    }

    [Test]
    public void the_Compile_values_of_a_singleton_are_burnt()
    {
        var app = CreateApp( """{ "Singletons": { "SelfConfigured": { "Cultures": "fr, en", "Delay": 3 } } }""" );
        SingletonCompileValues.Burn( TestHelper.Monitor, app, typeof( SelfConfiguredSingleton ), "SelfConfigured", "Singletons:SelfConfigured" ).ShouldBeTrue();
        app.CompileValues.ShouldBe( ["Singletons:SelfConfigured:Cultures"] );
    }

    [TestCase( "{}" )]
    [TestCase( """{ "Singletons": { "SelfConfigured": true } }""" )]
    public void without_section_nothing_is_burnt( string json )
    {
        var app = CreateApp( json );
        SingletonCompileValues.Burn( TestHelper.Monitor, app, typeof( SelfConfiguredSingleton ), "SelfConfigured", "Singletons:SelfConfigured" ).ShouldBeTrue();
        app.CompileValues.ShouldBeEmpty();
    }

    [TestCase( """{ "Singletons": { "SelfConfigured": false } }""", "The singleton 'SelfConfigured' is required: it can't be false." )]
    [TestCase( """{ "Singletons": { "SelfConfigured": { "Unknown": 1 } } }""", "Unknown" )]
    public void an_invalid_section_is_an_error( string json, string expected )
    {
        var app = CreateApp( json );
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            SingletonCompileValues.Burn( TestHelper.Monitor, app, typeof( SelfConfiguredSingleton ), "SelfConfigured", "Singletons:SelfConfigured" ).ShouldBeFalse();
            texts.ShouldContain( t => t.Contains( expected ), $"Expected: {expected}" );
        }
    }
}
