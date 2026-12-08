using CK.Core;
using System;
using System.IO;
using System.Linq;

namespace CK.Setup;

/// <summary>
/// Writes what the engines computed for each App (its <see cref="AppDescription"/>), after a successful run: the JSON of
/// its sections in the "architecture.json" of the host, their Markdown at the end of its "architecture.md" (after the
/// sections of the contributors). A failed run writes neither file: the last ones stay, as the generated code.
/// </summary>
static class AppDescriptionFiles
{
    /// <summary>
    /// The file written next to the "architecture.md" of each host: the description of the App for the tools.
    /// </summary>
    public const string FileName = "architecture.json";

    /// <summary>
    /// Writes the "architecture.json" and the "architecture.md" of each host.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="app">The configuration of the AppContext.</param>
    /// <param name="result">The result of a successful run.</param>
    /// <returns>True on success, false on error.</returns>
    public static bool Write( IActivityMonitor monitor, AppContextConfiguration app, EngineResult result )
    {
        bool success = true;
        foreach( var a in app.Apps )
        {
            var description = result.BinPaths.First( b => b.Configuration == a.BinPathConfiguration ).Description;
            foreach( var s in description.Sections ) a.AddArchitecture( s.Title, s.Markdown );
            success &= WriteFile( monitor, a.HostProjectPath.AppendPart( FileName ), description.ToJsonString() );
        }
        return app.WriteArchitecture( monitor ) && success;
    }

    static bool WriteFile( IActivityMonitor monitor, NormalizedPath file, string text )
    {
        try
        {
            if( File.Exists( file ) && File.ReadAllText( file ) == text ) return true;
            File.WriteAllText( file, text );
            monitor.Info( $"'{file}' written from the engine run." );
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( $"While writing '{file}'.", ex );
            return false;
        }
    }
}
