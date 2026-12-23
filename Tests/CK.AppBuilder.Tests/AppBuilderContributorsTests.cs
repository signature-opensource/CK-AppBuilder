using CK.Core;
using CK.Setup;
using NUnit.Framework;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using static CK.Testing.MonitorTestHelper;

[assembly: AppBuilderContributor( typeof( CK.AppBuilder.Tests.SecondContributor ) )]
[assembly: AppBuilderContributor( typeof( CK.AppBuilder.Tests.FirstContributor ) )]
[assembly: AppBuilderContributor( typeof( CK.AppBuilder.Tests.ThirdContributor ) )]
[assembly: AppBuilderContributor( typeof( CK.AppBuilder.Tests.ZeroContributor ) )]

namespace CK.AppBuilder.Tests;

public sealed class FirstContributor : IAppBuilderContributor
{
    public static readonly List<string> Calls = new();

    public bool Contribute( IActivityMonitor monitor, AppBuilderContext context )
    {
        Calls.Add( "First.Contribute" );
        return true;
    }

    public bool OnContributed( IActivityMonitor monitor, AppBuilderContext context )
    {
        Calls.Add( "First.OnContributed" );
        return true;
    }
}

// Requires the FirstContributor: a constructor parameter is a requirement.
public sealed class SecondContributor : IAppBuilderContributor
{
    public SecondContributor( FirstContributor first ) => First = first;

    public FirstContributor First { get; }

    public bool Contribute( IActivityMonitor monitor, AppBuilderContext context )
    {
        FirstContributor.Calls.Add( "Second.Contribute" );
        return true;
    }
}

// Runs before the FirstContributor: [RequiredBy] (read by the reader of the ResourceSpace).
[RequiredBy<FirstContributor>]
public sealed class ZeroContributor : IAppBuilderContributor
{
    public bool Contribute( IActivityMonitor monitor, AppBuilderContext context )
    {
        FirstContributor.Calls.Add( "Zero.Contribute" );
        return true;
    }
}

// Runs after the SecondContributor: a name based [Requires]. The optional requirement is not a contributor: ignored.
[Requires( "CK.AppBuilder.Tests.SecondContributor" )]
[OptionalRequires( "CK.AppBuilder.Tests.MissingContributor" )]
public sealed class ThirdContributor : IAppBuilderContributor
{
    public bool Contribute( IActivityMonitor monitor, AppBuilderContext context )
    {
        FirstContributor.Calls.Add( "Third.Contribute" );
        return true;
    }
}

[TestFixture]
public class AppBuilderContributorsTests
{
    [Test]
    public void the_contributors_are_found_and_ordered_by_their_requirements()
    {
        FirstContributor.Calls.Clear();
        var context = new AppBuilderContext( new EngineConfiguration(), [] );
        var contributors = AppBuilderContributors.Create( TestHelper.Monitor, TestHelper.BinFolder ).ShouldNotBeNull();
        AppBuilderContributors.Run( TestHelper.Monitor, context, contributors ).ShouldBeTrue();
        // Declared Second first: the requirements order them (Zero by its [RequiredBy], Second by its constructor parameter,
        // Third by its [Requires]).
        FirstContributor.Calls.ShouldBe( ["Zero.Contribute", "First.Contribute", "Second.Contribute", "Third.Contribute", "First.OnContributed"] );
    }

    [Test]
    public void the_types_are_found_once_and_new_contributors_are_created_from_them()
    {
        var types = AppBuilderContributors.FindTypes( TestHelper.Monitor, TestHelper.BinFolder ).ShouldNotBeNull();
        types.Select( t => t.Name ).ShouldBe( ["ZeroContributor", "FirstContributor", "SecondContributor", "ThirdContributor"] );
        var first = AppBuilderContributors.Create( TestHelper.Monitor, types ).ShouldNotBeNull();
        var second = AppBuilderContributors.Create( TestHelper.Monitor, types ).ShouldNotBeNull();
        first.Select( c => c.GetType() ).ShouldBe( types );
        second[0].ShouldNotBeSameAs( first[0] );
    }

    [Test]
    public void an_assembly_left_in_the_folder_by_an_earlier_build_is_ignored()
    {
        // A renamed project leaves its old assembly in the bin folder: it is not in the deps.json of the builder.
        // A builder failed to load it ("Unable to load '...\Auth3.Front.Builder.dll'" in the configurator's check),
        // this test host loads it: it must not even be looked at.
        var stale = Path.Combine( TestHelper.BinFolder, "Stale.Leftover.dll" );
        var builder = new PersistedAssemblyBuilder( new AssemblyName( "Stale.Leftover" ), typeof( object ).Assembly );
        builder.DefineDynamicModule( "Stale.Leftover" ).DefineType( "Stale.Leftover.Thing", TypeAttributes.Public ).CreateType();
        builder.Save( stale );
        bool loaded = true;
        try
        {
            using( TestHelper.Monitor.CollectTexts( out var texts ) )
            {
                AppBuilderContributors.Create( TestHelper.Monitor, TestHelper.BinFolder ).ShouldNotBeNull().Count.ShouldBe( 4 );
                texts.ShouldNotContain( t => t.Contains( "Stale.Leftover" ) );
            }
            loaded = AppDomain.CurrentDomain.GetAssemblies().Any( a => a.GetName().Name == "Stale.Leftover" );
            loaded.ShouldBeFalse();
        }
        finally
        {
            // A loaded assembly is locked: the next run overwrites it.
            if( !loaded ) File.Delete( stale );
        }
    }
}
