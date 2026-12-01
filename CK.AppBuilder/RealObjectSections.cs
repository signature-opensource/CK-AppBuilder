using CK.Core;
using CK.TypeSet;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace CK.Setup;

/// <summary>
/// The configurable real objects of the AppContext (<see cref="ConfigurableRealObjectAttribute"/>, the
/// <c>"RealObjects"</c> at the root of its "ckonf.json"), once the type sets of the Apps are known and before the
/// contributors run:
/// <list type="number">
///   <item>A key of <c>"RealObjects"</c> names a configurable real object of the AppContext (its types drive).</item>
///   <item>Each section is read and validated with the most specialized type of the whole AppContext (the unified group:
///   the leaves of the Apps must be on one chain of specializations, see <see cref="ConfigurableRealObjects"/>); it can't
///   be <c>false</c>.</item>
///   <item>Each App whose type set holds a real object receives its section with the keys of its own most specialized
///   type (<see cref="AppContextConfiguration.ProjectRealObjects"/>): an App without it receives nothing.</item>
///   <item>In each App, the section is read at start (a <c>"$LOCK"</c> can restrict it), its <c>[Compile]</c> values are
///   burnt (as the ones of a singleton, see <see cref="SingletonCompileValues"/>), its secrets are declared (a plain value
///   is reported) and the real object is described in the "architecture.md" of the host.</item>
/// </list>
/// </summary>
static class RealObjectSections
{
    public static bool Run( IActivityMonitor monitor, AppContextConfiguration configuration, BinPathTypeGroup.Result sets )
    {
        using var group = monitor.OpenInfo( "Projecting the configurable real objects." );
        // The unified group holds the real objects of all the Apps: the most specialized type of the whole AppContext.
        if( !ConfigurableRealObjects.TryCollect( monitor, sets.Groups[0].ConfiguredTypes.AllTypes.Select( t => t.Type ), out var all ) ) return false;
        var root = configuration.Configuration.TryGetSection( AppContextConfiguration.RealObjectsKey );
        bool success = true;
        foreach( var c in root?.GetChildren() ?? [] )
        {
            if( !all.Any( r => r.Name.Equals( c.Key, StringComparison.OrdinalIgnoreCase ) ) )
            {
                monitor.Error( $"\"{c.Path}\": no App of the AppContext holds the configurable real object '{c.Key}' (a missing package reference?)." );
                success = false;
            }
        }
        foreach( var r in all )
        {
            var key = root?.TryGetSection( r.Name );
            if( !ConfigurableTypePresence.TryGetPresence( monitor, key, TypeActivation.Required, "real object", r.Name, out _ )
                || TryRead( monitor, r, ConfigurableTypePresence.GetSection( key ), key?.Path ?? $"{configuration.Configuration.Path}:{r.SectionPath}" ) == null )
            {
                success = false;
            }
        }
        // The real objects of each App, the keys of its own type.
        var byApp = new Dictionary<AppConfiguration, IReadOnlyList<ConfigurableRealObject>>();
        foreach( var g in sets.Groups )
        {
            if( g.IsUnifiedPure ) continue;
            if( !ConfigurableRealObjects.TryCollect( monitor, g.ConfiguredTypes.AllTypes.Select( t => t.Type ), out var own ) )
            {
                success = false;
                continue;
            }
            if( own.Count == 0 ) continue;
            foreach( var a in configuration.Apps.Where( a => g.Configurations.Contains( a.BinPathConfiguration ) ) ) byApp.Add( a, own );
        }
        if( !success ) return false;
        if( !configuration.ProjectRealObjects( monitor, a => byApp.TryGetValue( a, out var own )
                                                                ? own.ToDictionary( r => r.Name,
                                                                                    r => (IReadOnlyCollection<string>)ConfigurationModelDescription.Get( r.Type ).Properties.Select( p => p.Name ).ToArray(),
                                                                                    StringComparer.OrdinalIgnoreCase )
                                                                : null ) )
        {
            return false;
        }
        foreach( var (a, own) in byApp )
        {
            var architecture = new StringBuilder();
            foreach( var r in own )
            {
                var path = r.SectionPath;
                var description = ConfigurationModelDescription.Get( r.Type );
                // Read at start: a "$LOCK" can restrict its values (to Compile: they are burnt).
                a.DeclareInitSection( path );
                var section = a.Configuration.TryGetSection( path );
                if( section != null ) SingletonCompileValues.BurnCompileValues( a, description, section, path );
                DeclareSecrets( a, description, path, 0 );
                // The App's view of the section (its own type): never a secret value.
                var model = TryRead( monitor, r, section, section?.Path ?? $"{a.Configuration.Path}:{path}" );
                if( model == null ) return false;
                if( architecture.Length > 0 ) architecture.Append( '\n' );
                architecture.Append( "### Real object `" ).Append( r.Name ).Append( '`' ).Append( '\n' ).Append( '\n' )
                            .Append( "Package: `" ).Append( r.Type.Assembly.GetName().Name ).Append( "`, type: `" ).Append( r.Type.ToCSharpName() ).Append( '`' ).Append( '\n' ).Append( '\n' );
                ConfigurationModelMarkdown.AppendTable( architecture, description, model, section?.GetChildren().Select( c => c.Key ) ?? [] );
            }
            a.AddArchitecture( "The real objects", architecture.ToString() );
        }
        return true;
    }

    // Reads (and validates) the whole model of a real object from its section.
    static object? TryRead( IActivityMonitor monitor, ConfigurableRealObject r, ImmutableConfigurationSection? section, string path )
    {
        if( !ConfigurationModelDescription.TryGet( r.Type, out var description, out var error ) )
        {
            monitor.Error( $"Invalid configuration model of the {r}. {error}" );
            return null;
        }
        var collector = new UserMessageCollector( new CurrentCultureInfo( new TranslationService(), NormalizedCultureInfo.CodeDefault ) );
        var model = ConfigurationModelReader.TryRead( description, [section], path, collector );
        collector.DumpLogs( monitor );
        return model;
    }

    // The secrets of a model ([ConfigurationSecret] properties): a plain value is reported (AppContextConfiguration.CheckSecrets).
    static void DeclareSecrets( AppConfiguration a, ConfigurationModelDescription d, string path, int depth )
    {
        if( depth > 8 ) return;
        foreach( var p in d.Properties )
        {
            var propertyPath = $"{path}:{p.Name}";
            if( p.IsSecret )
            {
                a.AddSecretKey( p.Kind switch
                {
                    ConfigurationPropertyKind.List => $"{propertyPath}:[*]",
                    ConfigurationPropertyKind.Dictionary => $"{propertyPath}:*",
                    _ => propertyPath
                } );
            }
            else if( p.Model != null )
            {
                DeclareSecrets( a, p.Model, p.Kind switch
                {
                    ConfigurationPropertyKind.List => $"{propertyPath}:[*]",
                    ConfigurationPropertyKind.Dictionary => $"{propertyPath}:*",
                    _ => propertyPath
                }, depth + 1 );
            }
        }
    }
}
