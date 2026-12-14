using CK.Core;
using CK.Setup;
using NUnit.Framework;
using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using static CK.Testing.MonitorTestHelper;

namespace CK.AppBuilder.Tests;

[TestFixture]
public class RequiredEnginesTests
{
    // A Model assembly ([IsModel]) that requires an engine that no project references, with one public type. It is
    // generated: a project of the solution would be in the type sets of the other tests.
    static Type CreateModelRequiring( string engine )
    {
        var name = new AssemblyName( $"CK.AppBuilder.Tests.Generated{Guid.NewGuid():N}" );
        var assembly = new PersistedAssemblyBuilder( name, typeof( object ).Assembly );
        assembly.SetCustomAttribute( new CustomAttributeBuilder( typeof( IsModelAttribute ).GetConstructor( Type.EmptyTypes )!, [] ) );
        assembly.SetCustomAttribute( new CustomAttributeBuilder( typeof( RequiredEngineAttribute ).GetConstructor( [typeof( string ), typeof( string )] )!,
                                                                 [engine, null] ) );
        var module = assembly.DefineDynamicModule( name.Name! );
        module.DefineType( "Generated.Model", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed ).CreateType();
        var folder = Path.Combine( Path.GetTempPath(), "CK.AppBuilder.Tests", Guid.NewGuid().ToString( "N" ) );
        Directory.CreateDirectory( folder );
        var path = Path.Combine( folder, name.Name + ".dll" );
        assembly.Save( path );
        return Assembly.LoadFrom( path ).GetType( "Generated.Model", throwOnError: true )!;
    }

    [Test]
    public void the_engines_that_the_Models_require_are_checked_with_the_sets_of_the_Apps_before_the_contributors()
    {
        // The contributors and the restrictions of the configuration ([ConfigurationLock]) come from the engines: a Builder
        // that lacks one reported an unknown kind of anchors (CK-Sample-AspNetAuth without CK.AppIdentity.Engine), not the
        // missing engine. The engine checked it, but too late.
        NormalizedPath root = Path.Combine( Path.GetTempPath(), "CK.AppBuilder.Tests", Guid.NewGuid().ToString( "N" ) );
        Directory.CreateDirectory( root );
        File.WriteAllText( root.AppendPart( "Sample.slnx" ), "<Solution />" );
        var builder = root.AppendPart( "Back.Builder" );
        Directory.CreateDirectory( builder );
        File.WriteAllText( builder.AppendPart( "ckonf.jsonc" ), """{ "App": {} }""" );
        Directory.CreateDirectory( root.AppendPart( "Back.App" ).Combine( "bin/Debug/net10.0" ) );
        Directory.CreateDirectory( root.AppendPart( "Back.Host" ) );
        AppContextConfiguration.Load( TestHelper.Monitor, builder, "bin/Debug/net10.0", null, out var engine ).ShouldNotBeNull();
        engine.ShouldNotBeNull().BinPaths.Single().Types.Add( CreateModelRequiring( "CK.AppBuilder.Tests.Missing.Engine" ) );
        using( TestHelper.Monitor.CollectTexts( out var texts ) )
        {
            CKomposableAppBuilder.ComputeAppSets( TestHelper.Monitor, engine ).ShouldBeNull();
            texts.ShouldContain( t => t.Contains( "'CK.AppBuilder.Tests.Missing.Engine', required by 'CK.AppBuilder.Tests.Generated" ) );
        }
    }
}
