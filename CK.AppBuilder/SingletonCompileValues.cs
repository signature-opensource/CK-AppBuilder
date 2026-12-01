using CK.Core;
using System;

namespace CK.Setup;

/// <summary>
/// Burns the Compile values of the model of an App singleton (<see cref="ConfigurationSectionAttribute"/>, its section
/// <c>"Singletons:X"</c>): they are never projected in the host's "appsettings.json", the run time reads them from the
/// generated code, and they are in the signature of the engine run (a change is seen). The engine side of the singleton
/// reads them too, in the run (<c>AppGenContext.TryReadConfiguration</c>): reading them twice is not a duplication.
/// <para>
/// The model of a singleton is the model parameter of its constructor, or the singleton itself when it is a
/// configuration model (an <see cref="IConfigurationModel"/>, see <c>ConfigurationOwner.TryGet</c>). A singleton configured
/// by its own properties has no Compile value.
/// </para>
/// </summary>
static class SingletonCompileValues
{
    public static bool Burn( IActivityMonitor monitor, AppConfiguration app, Type singleton, string name, string sectionPath )
    {
        // A singleton that is a configuration model is its own model (ConfigurationOwner.TryGet).
        if( !ConfigurationOwner.TryGet( singleton, out var modelType, out _, out var ownerError ) )
        {
            monitor.Error( $"Invalid configuration of the singleton '{name}'. {ownerError}" );
            return false;
        }
        if( modelType == null ) return true;
        var key = app.Configuration.TryGetSection( sectionPath );
        if( !ConfigurableTypePresence.TryGetPresence( monitor, key, TypeActivation.Required, "singleton", name, out _ ) ) return false;
        // No section (or a bare true): the defaults, nothing is burnt.
        var section = ConfigurableTypePresence.GetSection( key );
        if( section == null ) return true;
        if( !ConfigurationModelDescription.TryGet( modelType, out var description, out var error ) )
        {
            monitor.Error( $"Invalid configuration model of the singleton '{name}' ('{modelType.ToCSharpName()}'). {error}" );
            return false;
        }
        // The Compile view validates the Compile values (the other ones are read at run time).
        var collector = new UserMessageCollector( new CurrentCultureInfo( new TranslationService(), NormalizedCultureInfo.CodeDefault ) );
        var model = ConfigurationModelReader.TryRead( description, [section], section.Path, collector, compileView: true );
        collector.DumpLogs( monitor );
        if( model == null ) return false;
        BurnCompileValues( app, description, section, sectionPath );
        return true;
    }

    // The Compile keys written in the section (a nested model is entered for its own Compile keys). The sections of the
    // configurable real objects use it too (RealObjectSections).
    internal static void BurnCompileValues( AppConfiguration app, ConfigurationModelDescription d, ImmutableConfigurationSection s, string path )
    {
        foreach( var p in d.Properties )
        {
            if( s.TryGetSection( p.Name ) is not { } v ) continue;
            if( p.Level == ConfigurationLevel.Compile ) app.AddCompileValue( $"{path}:{v.Key}" );
            else if( p.Kind == ConfigurationPropertyKind.Model && p.Model != null ) BurnCompileValues( app, p.Model, v, $"{path}:{v.Key}" );
        }
    }
}
