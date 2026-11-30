using CK.Core;
using CK.TypeCache;
using CK.TypeSet;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace CK.Setup;

/// <summary>
/// Finds the AppContext aspects (<see cref="AppContextAspectAttribute"/>) in the type sets of the Apps, creates them from
/// their section of "ckonf.json" (the root "Aspects", with their options: <see cref="AppContextAspectOptionAttribute"/>)
/// and applies them, before the contributors run.
/// </summary>
static class AppContextAspects
{
    const string _optionAttributeHint = "[AppContextAspectOption] for the options of an AppContext aspect";

    // An ordered option of an aspect, as the selection sees it.
    sealed record AspectOption( OrderedConfigurableOption Ordered ) : IConfigurationOption
    {
        public string Name => Ordered.Option.Name;
        public bool IsEnabledByDefault => Ordered.Option.Activation != TypeActivation.Optional;
        public bool IsRequired => Ordered.Option.Activation == TypeActivation.Required;
        public IReadOnlyList<string> Requires => Ordered.Requires;
    }

    public static bool Run( IActivityMonitor monitor, AppBuilderContext context, BinPathTypeGroup.Result sets )
    {
        using var _ = monitor.OpenInfo( "Applying the aspects." );
        var builderAspects = new Dictionary<string, (ICachedType Type, IConfigurableTypeAttribute Attribute, List<AppConfiguration> Apps)>( StringComparer.OrdinalIgnoreCase );
        // The options of the aspects: the AppContext aspects take the options of all the groups.
        var allOptions = new List<ConfigurableOptionModel>();
        bool success = true;
        foreach( var g in sets.Groups )
        {
            if( g.IsUnifiedPure ) continue;
            var apps = context.Apps.Where( a => g.Configurations.Contains( a.BinPathConfiguration ) ).ToList();
            if( !ConfigurableOptions.TryCollect( monitor, g.ConfigurableTypes, [typeof( IAppContextAspect )], _optionAttributeHint, out var options ) )
            {
                success = false;
            }
            allOptions.AddRange( options.Where( o => !allOptions.Any( k => k.Type == o.Type ) ) );
            foreach( var t in g.ConfigurableTypes )
            {
                if( !t.TryGetConfigurableType( monitor, out var attr ) || attr == null || attr is IConfigurableOptionAttribute ) continue;
                if( attr is AppContextAspectAttribute )
                {
                    if( !builderAspects.TryGetValue( attr.Name, out var known ) )
                    {
                        builderAspects.Add( attr.Name, (t, attr, new List<AppConfiguration>( apps )) );
                    }
                    else if( known.Type != t )
                    {
                        monitor.Error( $"The AppContext aspect name '{attr.Name}' is declared by '{known.Type.CSharpName}' and '{t.CSharpName}': a name is unique." );
                        success = false;
                    }
                    else
                    {
                        known.Apps.AddRange( apps.Where( a => !known.Apps.Contains( a ) ) );
                    }
                }
            }
        }
        if( !success ) return false;
        // The aspects of each App, described in the "architecture.md" of its host.
        var architecture = new Dictionary<AppConfiguration, System.Text.StringBuilder>();
        foreach( var (name, (type, attr, apps)) in builderAspects.OrderBy( kv => kv.Key, StringComparer.OrdinalIgnoreCase ) )
        {
            if( !TryCreate( monitor, context, sets.TypeCache, name, type, attr, allOptions, FindMissingAspect, out var aspect, out var architectureSection ) )
            {
                success = false;
                continue;
            }
            if( aspect == null ) continue;
            foreach( var a in apps ) Describe( architecture, a, architectureSection );
            using( monitor.OpenTrace( $"AppContext aspect '{name}' ('{type.CSharpName}') for {apps.Select( a => a.ToString() ).Concatenate()}." ) )
            {
                success &= Call( monitor, name, () => aspect.Apply( monitor, context, apps ) );
            }
        }
        foreach( var (app, b) in architecture ) app.AddArchitecture( "The aspects", b.ToString() );
        return success;

        static void Describe( Dictionary<AppConfiguration, System.Text.StringBuilder> architecture, AppConfiguration app, string? description )
        {
            if( description == null ) return;
            if( !architecture.TryGetValue( app, out var b ) ) architecture.Add( app, b = new System.Text.StringBuilder() );
            else b.Append( '\n' );
            b.Append( description );
        }

        // An option of an aspect can require an AppContext aspect: "only with it", the required aspect must be present.
        // Names the missing one, null when it is present.
        string? FindMissingAspect( Type required )
        {
            foreach( var (name, (type, attr, _)) in builderAspects )
            {
                if( required.IsAssignableFrom( type.Type ) ) return IsPresent( context.Aspects, attr ) ? null : $"the AppContext aspect '{name}'";
            }
            return $"'{required.ToCSharpName()}' (not an aspect of the builder)";
        }
    }

    // The presence rule (the one of TryCreate, without its error).
    static bool IsPresent( AppAspects aspects, IConfigurableTypeAttribute attr ) => ConfigurableTypePresence.IsPresent( aspects.TryGetAspect( attr.Name ), attr.Activation );

    // The aspect is present when its key is declared (true or its section) or when it is not optional, unless its key is
    // false (an error for a Required one). Returns false on error, the aspect is null when it is not present.
    static bool TryCreate( IActivityMonitor monitor,
                           AppBuilderContext context,
                           GlobalTypeCache typeCache,
                           string name,
                           ICachedType type,
                           IConfigurableTypeAttribute attr,
                           IReadOnlyList<ConfigurableOptionModel> options,
                           Func<Type, string?> findMissingAspect,
                           out IAppContextAspectApply? aspect,
                           out string? architectureSection )
    {
        const string kind = "AppContext aspect";
        aspect = null;
        architectureSection = null;
        var section = context.Aspects.TryGetAspect( name );
        // The presence rule, shared with the engine (the handlers that read the configuration of a configurable type).
        if( !ConfigurableTypePresence.TryGetPresence( monitor, section, attr.Activation, kind, name, out var isPresent ) ) return false;
        if( !isPresent ) return true;
        if( !typeof( IAppContextAspectApply ).IsAssignableFrom( type.Type ) )
        {
            monitor.Error( $"The {kind} '{name}' ('{type.CSharpName}') must implement {nameof( IAppContextAspectApply )}: its Apply is what it does." );
            return false;
        }
        // The model of the aspect (designated by its constructor), if any.
        if( !ConfigurationOwner.TryGet( type.Type, out var modelType, out _, out var ownerError ) )
        {
            monitor.Error( $"Invalid configuration of the {kind} '{name}'. {ownerError}" );
            return false;
        }
        // The constructor: its optional section (or its model) and its optional options.
        var ctors = type.Type.GetConstructors();
        var parameters = ctors.Length == 1 ? ctors[0].GetParameters() : null;
        Type? optionsItemType = null;
        if( parameters != null )
        {
            foreach( var p in parameters )
            {
                if( p.ParameterType == typeof( IConfiguration ) || (modelType != null && p.ParameterType == modelType) ) continue;
                var item = GetOptionListItemType( p.ParameterType, type.Type );
                if( item == null || optionsItemType != null )
                {
                    parameters = null;
                    break;
                }
                optionsItemType = item;
            }
            if( parameters != null
                && (parameters.Count( p => p.ParameterType == typeof( IConfiguration ) ) > 1
                    || (modelType != null && parameters.Count( p => p.ParameterType == modelType ) > 1)) )
            {
                parameters = null;
            }
        }
        if( parameters == null )
        {
            monitor.Error( $"The {kind} '{name}' ('{type.CSharpName}') must have one public constructor whose optional parameters are its IConfiguration section (or its model), and its options (an IReadOnlyList of its option interface)." );
            return false;
        }
        // A bare "true" has no section.
        var aspectSection = ConfigurableTypePresence.GetSection( section );
        // The model is read (and validated) for the aspect: its options are reserved keys of its section.
        object? model = null;
        if( modelType != null )
        {
            if( !ConfigurationModelDescription.TryGet( modelType, out var description, out var error ) )
            {
                monitor.Error( $"Unable to read the configuration of the {kind} '{name}'. {error}" );
                return false;
            }
            var collector = new UserMessageCollector( new CurrentCultureInfo( new TranslationService(), NormalizedCultureInfo.CodeDefault ) );
            var path = section?.Path ?? $"Aspects:{name}";
            model = ConfigurationModelReader.TryRead( description,
                                                      [aspectSection],
                                                      path,
                                                      collector,
                                                      options.Where( o => o.Owner.IsAssignableFrom( type.Type ) ).Select( o => o.Name ) );
            collector.DumpLogs( monitor );
            if( model == null ) return false;
        }
        // The options of the aspect: the ones of an owner type assignable from it, ordered, selected and created.
        Array? createdOptions = null;
        var selectedNames = new List<string>();
        var applicable = options.Where( o => o.Owner.IsAssignableFrom( type.Type ) ).ToList();
        if( applicable.Count > 0 )
        {
            var ordered = ConfigurableOptions.TryOrder( monitor, typeCache, context.EngineConfiguration.RevertOrderingNames, type.Type, applicable );
            if( ordered == null ) return false;
            var infos = ordered.Select( o => new AspectOption( o ) ).ToList();
            if( !ConfigurationOptionSelector.TrySelect( monitor,
                                                        infos,
                                                        aspectSection,
                                                        out var selected,
                                                        o => o.Ordered.RequiredTypes.Select( findMissingAspect ).FirstOrDefault( m => m != null ) ) )
            {
                return false;
            }
            if( selected.Count > 0 )
            {
                if( optionsItemType == null )
                {
                    monitor.Error( $"The {kind} '{name}' ('{type.CSharpName}') has enabled options ('{selected.Select( s => s.Option.Name ).Concatenate( "', '" )}') but its constructor doesn't receive them (an IReadOnlyList of its option interface)." );
                    return false;
                }
                selectedNames.AddRange( selected.Select( s => s.Option.Name ) );
                createdOptions = Array.CreateInstance( optionsItemType, selected.Count );
                for( int i = 0; i < selected.Count; i++ )
                {
                    var (info, configuration) = selected[i];
                    if( !TryCreateOption( monitor, name, info.Ordered.Option, configuration, out var created ) ) return false;
                    if( !optionsItemType.IsInstanceOfType( created ) )
                    {
                        monitor.Error( $"The option '{info.Name}' ('{info.Ordered.Option.Type.CSharpName}') of the {kind} '{name}' is not a '{optionsItemType.ToCSharpName()}'." );
                        return false;
                    }
                    createdOptions.SetValue( created, i );
                }
            }
        }
        if( optionsItemType != null ) createdOptions ??= Array.CreateInstance( optionsItemType, 0 );
        var args = parameters.Select( p => p.ParameterType == typeof( IConfiguration )
                                            ? (object?)aspectSection
                                            : modelType != null && p.ParameterType == modelType ? model : createdOptions ).ToArray();
        try
        {
            aspect = (IAppContextAspectApply)ctors[0].Invoke( args );
            // Its description in the "architecture.md" of the hosts: its package, its options, its model (the defaults marked).
            var d = new System.Text.StringBuilder();
            d.Append( "### " ).Append( kind ).Append( " `" ).Append( name ).Append( '`' ).Append( '\n' ).Append( '\n' )
             .Append( "Package: `" ).Append( type.Type.Assembly.GetName().Name ).Append( '`' ).Append( '\n' );
            if( selectedNames.Count > 0 ) d.Append( '\n' ).Append( "Options: " ).Append( string.Join( ", ", selectedNames.Select( n => $"`{n}`" ) ) ).Append( '\n' );
            if( model != null && ConfigurationModelDescription.TryGet( model.GetType(), out var modelDescription, out _ ) )
            {
                d.Append( '\n' );
                ConfigurationModelMarkdown.AppendTable( d, modelDescription, model, aspectSection?.GetChildren().Select( c => c.Key ) ?? [] );
            }
            architectureSection = d.ToString();
            return true;
        }
        catch( TargetInvocationException ex ) when( ex.InnerException != null )
        {
            monitor.Error( $"Unable to create the {kind} '{name}' ({section?.Path ?? "no section"}): {ex.InnerException.Message}", ex.InnerException );
        }
        catch( Exception ex )
        {
            monitor.Error( $"Unable to create the {kind} '{name}' ({section?.Path ?? "no section"}).", ex );
        }
        return false;
    }

    // The item type of an IReadOnlyList<X> parameter where X is an option interface of the aspect (an
    // IConfigurableOption<TOwner> whose TOwner is assignable from the aspect type), null otherwise.
    static Type? GetOptionListItemType( Type parameterType, Type aspectType )
    {
        if( !parameterType.IsGenericType || parameterType.GetGenericTypeDefinition() != typeof( IReadOnlyList<> ) ) return null;
        var item = parameterType.GetGenericArguments()[0];
        var option = item.IsGenericType && item.GetGenericTypeDefinition() == typeof( IConfigurableOption<> )
                        ? item
                        : item.GetInterfaces().FirstOrDefault( i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof( IConfigurableOption<> ) );
        return option != null && option.GetGenericArguments()[0].IsAssignableFrom( aspectType ) ? item : null;
    }

    // An option of an aspect has one public constructor, without parameter or with its IConfiguration section.
    static bool TryCreateOption( IActivityMonitor monitor, string aspectName, ConfigurableOptionModel option, IConfiguration? configuration, out object created )
    {
        created = null!;
        var parameters = option.Constructor.GetParameters();
        if( parameters.Any( p => p.ParameterType != typeof( IConfiguration ) ) )
        {
            monitor.Error( $"The option '{option.Name}' ('{option.Type.CSharpName}') of the aspect '{aspectName}' must have one public constructor, without parameter or with its IConfiguration section." );
            return false;
        }
        try
        {
            created = option.Constructor.Invoke( parameters.Length == 0 ? [] : [configuration] );
            return true;
        }
        catch( TargetInvocationException ex ) when( ex.InnerException != null )
        {
            monitor.Error( $"Unable to create the option '{option.Name}' of the aspect '{aspectName}': {ex.InnerException.Message}", ex.InnerException );
        }
        catch( Exception ex )
        {
            monitor.Error( $"Unable to create the option '{option.Name}' of the aspect '{aspectName}'.", ex );
        }
        return false;
    }

    static bool Call( IActivityMonitor monitor, string name, Func<bool> f )
    {
        try
        {
            return f();
        }
        catch( Exception ex )
        {
            monitor.Error( $"The aspect '{name}' failed.", ex );
            return false;
        }
    }
}
