using CK.Core;
using CK.Setup;
using CK.TypeSet;
using NUnit.Framework;
using Shouldly;
using System;
using System.IO;
using System.Linq;
using static CK.Testing.MonitorTestHelper;

namespace CK.AppBuilder.Tests;

[ConfigurableRealObject( "Db" )]
public class AppDbServer : IRealObject, IConfigurationModel
{
    [ConfigurationSecret]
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

[TestFixture]
public class RealObjectSectionsTests
{
    // A solution with a "Backs.Builder" and the projects of the Apps "$Back1", "$Back2" and "$Back3", whose type sets are
    // the given types.
    static (AppContextConfiguration App, BinPathTypeGroup.Result Sets) Load( string realObjects, Type[] back1, Type[] back2, Type[] back3 )
    {
        NormalizedPath root = Path.Combine( Path.GetTempPath(), "CK.AppBuilder.Tests", Guid.NewGuid().ToString( "N" ) );
        Directory.CreateDirectory( root );
        File.WriteAllText( root.AppendPart( "Sample.slnx" ), "<Solution />" );
        var builder = root.AppendPart( "Backs.Builder" );
        Directory.CreateDirectory( builder );
        File.WriteAllText( builder.AppendPart( "ckonf.json" ), $$"""
            {
              "RealObjects": {{realObjects}},
              "Apps": [ { "Name": "$Back1" }, { "Name": "$Back2" }, { "Name": "$Back3" } ]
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

    [Test]
    public void each_App_receives_the_keys_of_its_most_specialized_type()
    {
        var (app, sets) = Load( """
            {
              "Db": {
                "ConnectionString": "Server=.;Database=Db",
                "Mode": "Fast",
                "Pool": 20
              }
            }
            """, [typeof( AppDbServer )], [typeof( AppDbServer ), typeof( PooledAppDbServer )], [] );
        RealObjectSections.Run( TestHelper.Monitor, app, sets ).ShouldBeTrue();
        var (back1, back2, back3) = (app.Apps[0], app.Apps[1], app.Apps[2]);

        // The section is validated with the most specialized type of the AppContext ("Pool" is a key), each App receives
        // the keys of its own type.
        back1.Configuration["RealObjects:Db:ConnectionString"].ShouldBe( "Server=.;Database=Db" );
        back1.Configuration["RealObjects:Db:Pool"].ShouldBeNull();
        back2.Configuration["RealObjects:Db:Pool"].ShouldBe( "20" );
        back3.Configuration.TryGetSection( "RealObjects" ).ShouldBeNull();

        // Read at start, the Compile values burnt, the secrets declared, described in the architecture.
        back1.InitSections.ShouldContain( "RealObjects:Db" );
        back1.CompileValues.ShouldBe( ["RealObjects:Db:Mode"] );
        back1.SecretKeys.ShouldBe( ["RealObjects:Db:ConnectionString"] );
        back1.Architecture.ShouldHaveSingleItem().Title.ShouldBe( "The real objects" );
        back1.Architecture[0].Markdown.ShouldContain( "### Real object `Db`" );
        back1.Architecture[0].Markdown.ShouldNotContain( "Database=Db" );
        back3.InitSections.ShouldBeEmpty();
        back3.Architecture.ShouldBeEmpty();
    }

    [Test]
    public void the_leaves_of_the_Apps_are_on_one_chain()
    {
        var (app, sets) = Load( "{}", [typeof( AppDbServer ), typeof( OtherAppDbServer )], [typeof( AppDbServer ), typeof( PooledAppDbServer )], [] );
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            RealObjectSections.Run( TestHelper.Monitor, app, sets ).ShouldBeFalse();
            texts.ShouldContain( t => t.Contains( "has 2 most specialized types" ) );
        }
    }

    [TestCase( """{ "Unknown": {} }""", "no App of the AppContext holds the configurable real object 'Unknown'" )]
    [TestCase( """{ "Db": false }""", "The real object 'Db' is required: it can't be false." )]
    [TestCase( """{ "Db": { "Pool": 3 } }""", "Unknown key" )]
    public void an_invalid_section_is_an_error( string realObjects, string expected )
    {
        // No App holds the specialization: "Pool" is not a key.
        var (app, sets) = Load( realObjects, [typeof( AppDbServer )], [typeof( AppDbServer )], [] );
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            RealObjectSections.Run( TestHelper.Monitor, app, sets ).ShouldBeFalse();
            texts.ShouldContain( t => t.Contains( expected ) );
        }
    }
}
