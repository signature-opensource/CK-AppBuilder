using CK.Core;
using CK.Engine.ReaDI;
using CK.Setup;
using CK.TypeCache;
using NUnit.Framework;
using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using static CK.Testing.MonitorTestHelper;

namespace CK.AppBuilder.Tests;

public sealed class DescribedAttribute : EngineAttribute
{
    public DescribedAttribute()
        : base( "CK.AppBuilder.Tests.DescribedAttributeImpl, CK.AppBuilder.Tests" )
    {
    }
}

/// <summary>
/// Adds the section "Test" to the description of the Apps that contain the decorated type.
/// </summary>
[ReaDI]
public sealed class DescribedAttributeImpl : EngineAttributeImpl<ICachedType, DescribedAttribute>
{
    [ReaDI]
    public void Describe( IActivityMonitor monitor, AppGenContext app, AppDescription description )
    {
        description.Add( monitor, "Test", new JsonObject { ["Type"] = DecoratedItem.Type.Name }, "The test section", "Described by the engine." );
    }
}

[Described]
public sealed class DescribedObject : IRealObject
{
}

[TestFixture]
public class AppDescriptionFilesTests
{
    [Test]
    public async Task the_description_of_an_App_is_written_after_the_run_in_its_host_Async()
    {
        NormalizedPath root = Path.Combine( Path.GetTempPath(), "CK.AppBuilder.Tests", Guid.NewGuid().ToString( "N" ) );
        Directory.CreateDirectory( root );
        File.WriteAllText( root.AppendPart( "Sample.slnx" ), "<Solution />" );
        var builder = root.AppendPart( "Backs.Builder" );
        Directory.CreateDirectory( builder );
        File.WriteAllText( builder.AppendPart( "ckonf.jsonc" ), """{ "Apps": { "$Back1": {}, "$Back2": {} } }""" );
        foreach( var a in new[] { "Back1", "Back2" } )
        {
            Directory.CreateDirectory( root.AppendPart( $"{a}.App" ).Combine( "bin/Debug/net10.0" ) );
            Directory.CreateDirectory( root.AppendPart( $"{a}.Host" ) );
        }
        var app = AppContextConfiguration.Load( TestHelper.Monitor, builder, "bin/Debug/net10.0", null, out var engine ).ShouldNotBeNull();
        engine.ShouldNotBeNull();
        foreach( var b in engine.BinPaths )
        {
            b.CompileOption = CompileOption.None;
            b.GenerateSourceFiles = false;
        }
        engine.BinPaths.Single( b => b.Name == "Back1" ).Types.Add( typeof( DescribedObject ) );
        app.WriteProjections( TestHelper.Monitor ).ShouldBeTrue();
        var back1 = app.Apps.Single( a => a.Name == "$Back1" );
        var back2 = app.Apps.Single( a => a.Name == "$Back2" );
        // The projections don't write the architecture: the run does.
        File.Exists( back1.HostProjectPath.AppendPart( AppContextConfiguration.ArchitectureFileName ) ).ShouldBeFalse();

        var result = await engine.RunAsync( TestHelper.Monitor, null, app.Configuration ).ShouldNotBeNull();
        result.Status.ShouldNotBe( RunStatus.Failed );
        AppDescriptionFiles.Write( TestHelper.Monitor, app, result ).ShouldBeTrue();

        File.ReadAllText( back1.HostProjectPath.AppendPart( AppDescriptionFiles.FileName ) ).ReplaceLineEndings( "\n" ).ShouldBe( """
            {
              "Test": {
                "Type": "DescribedObject"
              }
            }

            """.ReplaceLineEndings( "\n" ) );
        var architecture = File.ReadAllText( back1.HostProjectPath.AppendPart( AppContextConfiguration.ArchitectureFileName ) );
        architecture.ShouldContain( "## The test section" );
        architecture.ShouldContain( "Described by the engine." );
        // An App without section has an empty description.
        File.ReadAllText( back2.HostProjectPath.AppendPart( AppDescriptionFiles.FileName ) ).Trim().ShouldBe( "{}" );
        File.ReadAllText( back2.HostProjectPath.AppendPart( AppContextConfiguration.ArchitectureFileName ) ).ShouldNotContain( "The test section" );
    }
}
