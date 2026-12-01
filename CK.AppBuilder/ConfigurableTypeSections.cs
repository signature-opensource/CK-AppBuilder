using CK.Core;
using CK.TypeSet;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace CK.Setup;

/// <summary>
/// The configurable real objects and the configurable singletons of the AppContext (the configurable types without
/// activation: <see cref="ConfigurableRealObjectAttribute"/>, <see cref="ConfigurableSingletonAttribute"/>), once the
/// type sets of the Apps are known and before the contributors run. One pass for the two kinds:
/// <list type="number">
///   <item>The configurable types of each type set are collected and checked (<see cref="ConfigurableTypes.TryCollect"/>).</item>
///   <item>The section of a real object (a root key of the AppContext) is read and validated with its most specialized
///   type in the whole AppContext (the unified group: the leaves of the Apps must be on one chain of specializations);
///   it can't be <c>false</c>.</item>
///   <item>Each App whose type set holds a real object receives its section, at its root, with the keys of its own most
///   specialized type (<see cref="AppContextConfiguration.ProjectRealObjects"/>): an App without it receives nothing,
///   and a root key of the AppContext that is not a real object of an App is an error.</item>
///   <item>In each App, the section of each configurable type (the root key of its name: a real object projected from
///   the AppContext, a singleton of the App) is declared from the description of its model (<see cref="Declare"/>): it
///   is read at start (a <c>"$LOCK"</c> can restrict it), its <c>[Compile]</c> values are burnt, its secrets, its values
///   per deployment and its run values are declared. The whole model is read and validated (the App's view, with its
///   own most specialized type) and described in the "architecture.md" of the host.</item>
/// </list>
/// The other root keys of an App are not judged here: the builder trusts what it doesn't own (its host reads them).
/// </summary>
static class ConfigurableTypeSections
{
    public static bool Run( IActivityMonitor monitor, AppContextConfiguration configuration, BinPathTypeGroup.Result sets )
    {
        using var group = monitor.OpenInfo( "Handling the configurable real objects and singletons." );
        // The configurable types of each type set, collected once: their errors are logged once.
        bool success = true;
        var byGroup = new Dictionary<BinPathTypeGroup, IReadOnlyList<ConfigurableType>>();
        foreach( var g in sets.Groups )
        {
            if( ConfigurableTypes.TryCollect( monitor, g.ConfiguredTypes.AllTypes.Select( t => t.Type ), out var all ) ) byGroup.Add( g, all );
            else success = false;
        }
        if( !success ) return false;
        // The unified group holds the real objects of all the Apps: the most specialized type of the whole AppContext.
        var root = configuration.Configuration;
        foreach( var r in byGroup[sets.Groups[0]].Where( c => c.Kind == ConfigurableTypeKind.RealObject ) )
        {
            var key = root.TryGetSection( r.Name );
            if( !ConfigurableTypePresence.CheckWithoutActivation( monitor, key, "real object", r.Name )
                || !TryGetDescription( monitor, r, out var description )
                || TryRead( monitor, description, ConfigurableTypePresence.GetSection( key ), key?.Path ?? $"{root.Path}:{r.Name}", compileView: false ) == null )
            {
                success = false;
            }
        }
        // The configurable types of each App: the model of each one is its own most specialized type.
        var byApp = new Dictionary<AppConfiguration, IReadOnlyList<ConfigurableType>>();
        foreach( var g in sets.Groups )
        {
            if( g.IsUnifiedPure || byGroup[g].Count == 0 ) continue;
            foreach( var a in configuration.Apps.Where( a => g.Configurations.Contains( a.BinPathConfiguration ) ) ) byApp.Add( a, byGroup[g] );
        }
        if( !success ) return false;
        if( !configuration.ProjectRealObjects( monitor, a => byApp.TryGetValue( a, out var own )
                                                                ? own.Where( c => c.Kind == ConfigurableTypeKind.RealObject )
                                                                     .ToDictionary( r => r.Name,
                                                                                    r => (IReadOnlyCollection<string>)ConfigurationModelDescription.Get( r.Type ).Properties.Select( p => p.Name ).ToArray(),
                                                                                    StringComparer.OrdinalIgnoreCase )
                                                                : null ) )
        {
            return false;
        }
        foreach( var (a, own) in byApp )
        {
            // The values of a fleet App may hold the placeholders of its instances: only its Compile values are read.
            bool isTemplate = ConfigurationTemplate.IsTemplate( a.Configuration );
            var realObjects = new StringBuilder();
            var singletons = new StringBuilder();
            foreach( var c in own )
            {
                bool isRealObject = c.Kind == ConfigurableTypeKind.RealObject;
                var kind = isRealObject ? "real object" : "singleton";
                // The root key of the App is the section of the type, written or not.
                a.DeclareConfigurableTypeKey( c.Name );
                var key = a.Configuration.TryGetSection( c.Name );
                if( !ConfigurableTypePresence.CheckWithoutActivation( monitor, key, kind, c.Name )
                    || !TryGetDescription( monitor, c, out var description )
                    || !Declare( monitor, a, description, c.Name, ConfigurableTypePresence.GetSection( key ) ) )
                {
                    success = false;
                    continue;
                }
                var section = ConfigurableTypePresence.GetSection( key );
                // The App's view of the section (its own type): never a secret value. The section of a real object comes
                // from the AppContext: it has no placeholder.
                bool compileView = isTemplate && !isRealObject;
                var model = TryRead( monitor, description, section, section?.Path ?? $"{a.Configuration.Path}:{c.Name}", compileView );
                if( model == null )
                {
                    success = false;
                    continue;
                }
                var architecture = isRealObject ? realObjects : singletons;
                if( architecture.Length > 0 ) architecture.Append( '\n' );
                architecture.Append( isRealObject ? "### Real object `" : "### Singleton `" ).Append( c.Name ).Append( '`' ).Append( '\n' ).Append( '\n' )
                            .Append( "Package: `" ).Append( c.Type.Assembly.GetName().Name ).Append( "`, type: `" ).Append( c.Type.ToCSharpName() ).Append( '`' ).Append( '\n' ).Append( '\n' );
                if( compileView )
                {
                    architecture.Append( "The App is a fleet: its Compile values only (the other ones are the ones of each instance)." ).Append( '\n' ).Append( '\n' );
                }
                ConfigurationModelMarkdown.AppendTable( architecture, description, model, section?.GetChildren().Select( k => k.Key ) ?? [], compileView );
            }
            if( realObjects.Length > 0 ) a.AddArchitecture( "The real objects", realObjects.ToString() );
            if( singletons.Length > 0 ) a.AddArchitecture( "The singletons", singletons.ToString() );
        }
        return success;
    }

    /// <summary>
    /// Declares, in an App, a section that a configuration model describes: the section is read at start (a
    /// <c>"$LOCK"</c> can restrict its values), the <c>[Compile]</c> values that it writes are burnt (never projected in
    /// the host's "appsettings.json": the run time reads them from the generated code, and they are in the signature of
    /// the engine run), and its secrets (a plain value is reported: <see cref="AppContextConfiguration.CheckSecrets"/>),
    /// its values per deployment and its run values (<see cref="ConfigurationRunValue"/>) are declared. Everything comes
    /// from the description of the model: nothing is declared by hand.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="app">The App.</param>
    /// <param name="description">The description of the model of the section.</param>
    /// <param name="path">The path of the section, relative to the configuration of the App.</param>
    /// <param name="section">The section when the configuration writes it.</param>
    /// <returns>True on success, false on error (an invalid run value).</returns>
    internal static bool Declare( IActivityMonitor monitor,
                                  AppConfiguration app,
                                  ConfigurationModelDescription description,
                                  string path,
                                  ImmutableConfigurationSection? section )
    {
        if( !ConfigurationRunValue.TryCollect( description, out var runValues, out var error ) )
        {
            monitor.Error( $"Invalid run values of the configuration model of \"{app.Configuration.Path}:{path}\". {error}" );
            return false;
        }
        app.DeclareInitSection( path );
        if( section != null ) BurnCompileValues( app, description, section, path );
        DeclareSecretsAndPerDeployment( app, description, path, 0 );
        foreach( var v in runValues ) app.DeclareRunValue( $"{path}:{v.Path}" );
        return true;
    }

    // The Compile keys written in the section (a nested model is entered for its own Compile keys).
    static void BurnCompileValues( AppConfiguration app, ConfigurationModelDescription d, ImmutableConfigurationSection s, string path )
    {
        foreach( var p in d.Properties )
        {
            if( s.TryGetSection( p.Name ) is not { } v ) continue;
            if( p.Level == ConfigurationLevel.Compile ) app.AddCompileValue( $"{path}:{v.Key}" );
            else if( p.Kind == ConfigurationPropertyKind.Model && p.Model != null ) BurnCompileValues( app, p.Model, v, $"{path}:{v.Key}" );
        }
    }

    // The secrets (a ConfigurationSecretValue, or a [ConfigurationSecret] property) and the values per deployment
    // ([ConfigurationPerDeployment]) of a model, in its nested models too.
    static void DeclareSecretsAndPerDeployment( AppConfiguration a, ConfigurationModelDescription d, string path, int depth )
    {
        if( depth > 8 ) return;
        foreach( var p in d.Properties )
        {
            var propertyPath = $"{path}:{p.Name}";
            var itemPath = p.Kind switch
            {
                ConfigurationPropertyKind.List => $"{propertyPath}:[*]",
                ConfigurationPropertyKind.Dictionary => $"{propertyPath}:*",
                _ => propertyPath
            };
            if( p.IsPerDeployment ) a.AddPerDeploymentKey( propertyPath );
            if( p.IsSecret ) a.AddSecretKey( itemPath );
            else if( p.Model != null ) DeclareSecretsAndPerDeployment( a, p.Model, itemPath, depth + 1 );
        }
    }

    static bool TryGetDescription( IActivityMonitor monitor, ConfigurableType c, out ConfigurationModelDescription description )
    {
        if( ConfigurationModelDescription.TryGet( c.Type, out description!, out var error ) ) return true;
        monitor.Error( $"Invalid configuration model of the {c}. {error}" );
        return false;
    }

    // Reads the model of a section: the whole model, validated, or its Compile view.
    static object? TryRead( IActivityMonitor monitor, ConfigurationModelDescription description, ImmutableConfigurationSection? section, string path, bool compileView )
    {
        var collector = new UserMessageCollector( new CurrentCultureInfo( new TranslationService(), NormalizedCultureInfo.CodeDefault ) );
        var model = ConfigurationModelReader.TryRead( description, [section], path, collector, compileView: compileView );
        collector.DumpLogs( monitor );
        return model;
    }
}
