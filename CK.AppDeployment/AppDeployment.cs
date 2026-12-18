using CK.Core;
using CK.Transform.Core;
using CK.Xml.Transform;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CK.Setup;

/// <summary>
/// Builds the deployments of a solution (see <see cref="CentralDeployment"/>): the "Deployment/GenerateAssets.cs" of the
/// solution is
/// <code>
/// #:package CK.AppDeployment@x.y.z
/// return await CK.Setup.AppDeployment.RunAsync( args );
/// </code>
/// CKli runs it after the build of the repository, in the "Deployment" folder, with the version as the first argument
/// (the other ones are deployment names: all the deployments without them). For each deployment and each deployed
/// AppContext (<see cref="CentralDeploymentSettings.AppContexts"/>), it generates in "Deployment/.build/{AssetName}" (ignored by
/// git) a copy of the builder and of the hosts of its Apps (the files git tracks, the project references re-targeted: the
/// ".App" projects are the original ones), with a <see cref="CentralDeployment.BuilderFileName"/> that makes the builder
/// project the deployment, then publishes each host in "Deployment/Assets/{AssetName}-{App}" (CKli zips each folder of
/// "Assets": one asset per App, "Production-Auth3.Front.zip"), or "Deployment/Assets/{AssetName}/{App}" with the
/// <see cref="CentralDeploymentSettings.SingleZipAsset"/> setting (one asset per deployment, "Production.zip"). The MSBuild properties of the publication of a host (the "Publish" settings of
/// the deployment and of its App: <see cref="CentralDeploymentSettings.GetPublishProperties"/>) are written in the copied
/// host project, not on the command line: a global property would reach the generated builder too (it runs on the build
/// machine). The manifest written by the builder, with the version, is added to the "CK.AppHost.Published.json" of the
/// published host ("Deployment").
/// </summary>
public static partial class AppDeployment
{
    /// <summary>
    /// The folder of the generated builders and hosts, in the "Deployment" folder (ignored by git).
    /// </summary>
    public const string WorkFolderName = CentralDeployment.WorkFolderName;

    /// <summary>
    /// The folder of the assets, in the "Deployment" folder (CKli's: emptied before the run, its folders are zipped).
    /// </summary>
    public const string AssetsFolderName = "Assets";

    /// <summary>
    /// The file that the publication of a host writes next to its executable (CK.AppHost): the manifest of the deployment
    /// is added to it.
    /// </summary>
    public const string PublishedFileName = "CK.AppHost.Published.json";

    // The folders and files of a generated project that are kept from one run to another (the incremental builds, the
    // installed packages of the client applications: their yarn cache and Plug'n'Play files).
    static readonly string[] _keptFolders = ["bin", "obj", "node_modules", ".angular"];
    static readonly string[] _keptYarnFolders = ["cache", "unplugged"];
    static readonly string[] _keptFiles = [".pnp.cjs", ".pnp.loader.mjs", "install-state.gz"];

    /// <summary>
    /// Builds the deployments: the arguments are the version, then the names of the deployments to build (all of them
    /// when there is none). The current directory is in the solution (CKli runs it in the "Deployment" folder).
    /// </summary>
    /// <param name="args">The version, then the deployment names.</param>
    /// <returns>0 on success, 1 on error.</returns>
    public static async Task<int> RunAsync( string[] args )
    {
        var monitor = new ActivityMonitor();
        monitor.Output.RegisterClient( new ActivityMonitorConsoleClient() );
        try
        {
            if( args.Length == 0 || string.IsNullOrWhiteSpace( args[0] ) )
            {
                monitor.Error( "The version is expected as the first argument (then the names of the deployments to build: all of them by default)." );
                return 1;
            }
            return await RunAsync( monitor, Environment.CurrentDirectory, args[0], args[1..] ).ConfigureAwait( false ) ? 0 : 1;
        }
        catch( Exception ex )
        {
            monitor.Error( ex );
            return 1;
        }
        finally
        {
            monitor.MonitorEnd();
        }
    }

    /// <summary>
    /// Builds deployments of the solution of a folder.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="folder">A folder of the solution (its "Deployment" folder).</param>
    /// <param name="version">The version of the build.</param>
    /// <param name="names">The names of the deployments to build: all of them when empty.</param>
    /// <returns>True on success, false on error (errors are logged).</returns>
    public static async Task<bool> RunAsync( IActivityMonitor monitor, NormalizedPath folder, string version, IReadOnlyList<string> names )
    {
        if( !CentralConfiguration.TryLoad( monitor, folder, out var central ) ) return false;
        if( central == null )
        {
            monitor.Error( $"No central configuration ('{CK.Packaging.Abstractions.CKonfFile.FileName}' at the root of the repository) above '{folder}'." );
            return false;
        }
        if( !CentralDeployment.TryLoad( monitor, central, out var all ) ) return false;
        var deployments = new List<CentralDeployment>();
        foreach( var n in names )
        {
            var d = all.FirstOrDefault( d => d.Name.Equals( n, StringComparison.OrdinalIgnoreCase ) || d.AssetName.Equals( n, StringComparison.OrdinalIgnoreCase ) );
            if( d == null )
            {
                monitor.Error( $"Unknown deployment '{n}': the deployments are '{all.Select( d => d.Name ).Concatenate( "', '" )}'." );
                return false;
            }
            if( !deployments.Contains( d ) ) deployments.Add( d );
        }
        if( names.Count == 0 ) deployments.AddRange( all );
        if( deployments.Count == 0 )
        {
            monitor.Warn( $"No deployment to build in '{central.RootFolder.AppendPart( CentralDeployment.FolderName )}'." );
            return true;
        }
        var deploymentFolder = central.RootFolder.AppendPart( CentralDeployment.FolderName );
        var work = deploymentFolder.AppendPart( WorkFolderName );
        Directory.CreateDirectory( work );
        File.WriteAllText( work.AppendPart( ".gitignore" ), "*" + Environment.NewLine );
        var tracked = await GetTrackedFilesAsync( monitor, central.RootFolder ).ConfigureAwait( false );
        if( tracked == null ) return false;
        var informationalVersion = await GetInformationalVersionAsync( monitor, central.RootFolder, version ).ConfigureAwait( false );
        if( informationalVersion == null ) return false;
        var packageVersions = ReadPackageVersions( monitor, deploymentFolder.AppendPart( ScriptFileName ) );
        if( packageVersions == null ) return false;
        foreach( var d in deployments )
        {
            using( monitor.OpenInfo( $"Building the deployment '{d.Name}' (asset '{d.AssetName}')." ) )
            {
                if( !await BuildAsync( monitor, central, d, version, informationalVersion, deploymentFolder.AppendPart( AssetsFolderName ), tracked, packageVersions ).ConfigureAwait( false ) )
                {
                    return false;
                }
            }
        }
        return true;
    }

    static async Task<bool> BuildAsync( IActivityMonitor monitor,
                                        CentralConfiguration central,
                                        CentralDeployment deployment,
                                        string version,
                                        string informationalVersion,
                                        NormalizedPath assets,
                                        IReadOnlyList<string> tracked,
                                        IReadOnlyDictionary<string, string> packageVersions )
    {
        var hosts = new List<(NormalizedPath Project, CentralApp App)>();
        // The engines added to the generated Builder of each host (its AppContext's).
        var addedEngines = new Dictionary<NormalizedPath, IReadOnlyList<(string Id, string Version)>>();
        foreach( var b in deployment.DeployedAppContexts )
        {
            var original = central.FindAppContext( b.Name );
            if( original == null )
            {
                monitor.Error( $"The AppContext '{b.Name}' of the deployment '{deployment.Name}' is not an AppContext of the solution: a deployment builds the projects of the solution." );
                return false;
            }
            // The generated Builder keeps the path of the original one ("Front/Front.Builder"), its hosts are next to it.
            var builderFolder = CentralDeployment.GetGeneratedBuilderFolder( deployment.Name, original );
            var builderProject = FindProject( monitor, original.BuilderFolder );
            if( builderProject == null ) return false;
            var copies = new Dictionary<string, NormalizedPath>( StringComparer.OrdinalIgnoreCase )
            {
                { builderProject, builderFolder.AppendPart( Path.GetFileName( builderProject ) ) }
            };
            var appHosts = new List<(CentralApp App, NormalizedPath Copy, NormalizedPath Project)>();
            foreach( var a in b.Apps )
            {
                var o = original.Apps.FirstOrDefault( x => x.Name.Equals( a.Name, StringComparison.OrdinalIgnoreCase ) );
                if( o == null )
                {
                    monitor.Error( $"The {a} of the deployment '{deployment.Name}' is not an App of the AppContext '{b.Name}' of the solution." );
                    return false;
                }
                var hostProject = FindProject( monitor, o.HostProjectFolder );
                if( hostProject == null ) return false;
                // The packages that the deployment adds to the App: a wrapper project references the original ".App"
                // project and them; the generated Builder and host reference the wrapper instead of the original.
                var packages = deployment.Settings.GetPackages( o.Name );
                if( packages.Count > 0 )
                {
                    var appProject = FindProject( monitor, o.AppProjectFolder );
                    if( appProject == null ) return false;
                    var wrapper = WriteWrapperProject( monitor, deployment, a, appProject.Value, deployment.GetAppProjectFolder( builderFolder, o ), packages, packageVersions );
                    if( wrapper == null ) return false;
                    copies.Add( appProject.Value, wrapper.Value );
                }
                // Next to the generated Builder, named like the original (its projection says so).
                var copy = CentralDeployment.GetGeneratedHostFolder( deployment.Name, o );
                var copiedProject = copy.AppendPart( Path.GetFileName( hostProject ) );
                copies.Add( hostProject, copiedProject );
                appHosts.Add( (o, copy, copiedProject) );
            }
            if( !CopyProject( monitor, central.RootFolder, original.BuilderFolder, builderFolder, tracked, copies, isHost: false ) ) return false;
            // The copied configuration of the original Builder (of any name): the deployment writes its own.
            File.Delete( builderFolder.AppendPart( CK.Packaging.Abstractions.CKonfFile.FileName ) );
            File.Delete( builderFolder.AppendPart( CK.Packaging.Abstractions.CKonfFile.FallbackFileName ) );
            deployment.WriteBuilderFile( builderFolder, b.Name );
            // The added packages may require engines that the Builder doesn't reference: the restored closure of the
            // generated Builder (it references the wrappers) tells.
            if( copies.Count > appHosts.Count + 1 )
            {
                var generatedBuilder = copies[builderProject.Value];
                var engines = await AddMissingEnginesAsync( monitor,
                                                            deployment,
                                                            generatedBuilder,
                                                            builderFolder.Combine( "obj/project.assets.json" ),
                                                            packageVersions,
                                                            async () =>
                                                            {
                                                                if( await RunProcessAsync( monitor, "dotnet", ["restore", generatedBuilder], builderFolder ).ConfigureAwait( false ) == 0 ) return true;
                                                                monitor.Error( $"The restore of the generated Builder '{generatedBuilder}' failed." );
                                                                return false;
                                                            } ).ConfigureAwait( false );
                if( engines == null ) return false;
                foreach( var (_, _, project) in appHosts ) addedEngines[project] = engines;
            }
            foreach( var (o, copy, project) in appHosts )
            {
                if( !CopyProject( monitor, central.RootFolder, o.HostProjectFolder, copy, tracked, copies, isHost: true ) ) return false;
                if( !WritePublishProperties( monitor, project, deployment, o.Name ) ) return false;
                hosts.Add( (project, o) );
            }
        }
        if( hosts.Count == 0 )
        {
            monitor.Warn( $"The deployment '{deployment.Name}' deploys no AppContext." );
            return true;
        }
        foreach( var (project, app) in hosts )
        {
            // The asset is named after the projects of the App: an asset is a host, ".Host" says nothing.
            var name = app.ProjectName;
            var output = assets.Combine( deployment.GetAssetFolder( app ) );
            using( monitor.OpenInfo( $"Publishing '{name}' in '{output}'." ) )
            {
                var arguments = new List<string> { "publish", project, "-c", "Release", "-o", output, $"-p:Version={version}",
                                                   // As CKli builds: the version, its commit and its date.
                                                   $"-p:InformationalVersion={informationalVersion}",
                                                   "-p:ContinuousIntegrationBuild=true",
                                                   // The "#Dev" folder is the development's: a deployment never writes in it.
                                                   "-p:CKAppIdentityDevFolder=false" };
                var lines = new List<string>();
                if( await RunProcessAsync( monitor, "dotnet", arguments, project.RemoveLastPart(), lines ).ConfigureAwait( false ) != 0 )
                {
                    // The errors of MSBuild (a failing builder: see its Logs folder), or the end of the output.
                    var errors = lines.Where( l => l.Contains( ": error " ) ).Distinct().ToList();
                    foreach( var l in errors.Count > 0 ? errors : lines.TakeLast( 30 ) ) monitor.Error( l );
                    monitor.Error( $"The publication of '{name}' for the deployment '{deployment.Name}' failed: the generated projects are in '{project.RemoveLastPart( 2 )}' (the logs of a builder are in its Logs folder)." );
                    return false;
                }
                // The manifest written by the builder, with the version, in the file of the published host.
                var manifest = project.RemoveLastPart().Combine( AppContextConfiguration.DeploymentManifestFileName );
                var published = output.AppendPart( PublishedFileName );
                if( !File.Exists( manifest ) || !File.Exists( published ) )
                {
                    monitor.Error( $"The publication of '{name}' has no '{(File.Exists( manifest ) ? published : manifest)}': its builder writes the manifest, the build targets of CK.AppHost the published file." );
                    return false;
                }
                var deploymentNode = (JsonObject)JsonNode.Parse( File.ReadAllText( manifest ) )!;
                deploymentNode.Insert( 1, "Version", version );
                var publishedNode = (JsonObject)JsonNode.Parse( File.ReadAllText( published ) )!;
                publishedNode["Deployment"] = deploymentNode;
                File.WriteAllText( published, publishedNode.ToJsonString( new JsonSerializerOptions { WriteIndented = true } ) + Environment.NewLine );
                // The architecture written by the builder (the App, the deployment), and the publication.
                var architecture = project.RemoveLastPart().AppendPart( AppContextConfiguration.ArchitectureFileName );
                if( !File.Exists( architecture ) )
                {
                    monitor.Error( $"The publication of '{name}' has no '{architecture}': the builder of the deployment writes it." );
                    return false;
                }
                var packages = deployment.Settings.GetPackages( app.Name ).Select( p => (p, packageVersions.GetValueOrDefault( p ) ?? "?") ).ToList();
                File.WriteAllText( output.AppendPart( AppContextConfiguration.ArchitectureFileName ),
                                   File.ReadAllText( architecture ).TrimEnd() + Environment.NewLine + Environment.NewLine
                                   + DescribePublication( version, informationalVersion, packages, addedEngines.GetValueOrDefault( project ) ?? [] ) );
            }
        }
        return true;
    }

    /// <summary>
    /// The "The publication" section that ends the "architecture.md" of a published host: what only the publication knows
    /// (its version, its commit, the packages that the deployment adds and the engines that they need).
    /// </summary>
    /// <param name="version">The version.</param>
    /// <param name="informationalVersion">The informational version (the version, the commit, its date).</param>
    /// <param name="packages">The packages that the deployment adds to the App, with their versions.</param>
    /// <param name="engines">The engines added to the generated Builder, with their versions.</param>
    /// <returns>The section (Markdown).</returns>
    internal static string DescribePublication( string version,
                                                string informationalVersion,
                                                IReadOnlyList<(string Id, string Version)> packages,
                                                IReadOnlyList<(string Id, string Version)> engines )
    {
        var nl = Environment.NewLine;
        var b = new System.Text.StringBuilder();
        b.Append( "## The publication" ).Append( nl ).Append( nl )
         .Append( "- Version: `" ).Append( version ).Append( '`' ).Append( nl )
         .Append( "- Build: `" ).Append( informationalVersion ).Append( '`' ).Append( nl )
         .Append( "- Packages added by the deployment: " ).Append( List( packages ) ).Append( nl )
         .Append( "- Engines added to the Builder: " ).Append( List( engines ) ).Append( nl );
        return b.ToString();

        static string List( IReadOnlyList<(string Id, string Version)> l ) => l.Count == 0 ? "*(none)*" : string.Join( ", ", l.Select( p => $"`{p.Id}@{p.Version}`" ) );
    }

    // The publication properties of an App, in a PropertyGroup at the end of its copied host project: they apply to the
    // host only (a global property would reach the generated builder that runs during its build).
    internal static bool WritePublishProperties( IActivityMonitor monitor, NormalizedPath project, CentralDeployment deployment, string appName )
    {
        var properties = deployment.Settings.GetPublishProperties( appName );
        if( properties.Count == 0 ) return true;
        return EditProject( monitor, project, ( editor, root ) =>
        {
            // An XML comment only forbids "--": the name is written as it is.
            var group = editor.AddXmlElement( monitor, root, $"""
                <!-- The publication properties of the deployment '{deployment.Name.Replace( "--", "- -" )}' (CK.AppDeployment). -->
                <PropertyGroup />
                """ );
            foreach( var (name, value) in properties )
            {
                if( group == null ) return false;
                group = editor.AddXmlElement( monitor, group, $"<{name}>{XmlEncoding.EscapeText( value )}</{name}>" )?.ParentElement;
            }
            return group != null;
        } );
    }

    // Parses a project file with the XML language, calls the edit on its root element and writes it on success.
    static bool EditProject( IActivityMonitor monitor, NormalizedPath project, Func<SourceCodeEditor, XmlElementSpan, bool> edit )
    {
        var r = new XmlAnalyzer().TryParse( monitor, File.ReadAllText( project ) );
        if( r == null )
        {
            monitor.Error( $"Unable to parse '{project}'." );
            return false;
        }
        var root = r.SourceCode.GetXmlRootElement();
        if( root == null || !root.HasName( "Project", StringComparison.OrdinalIgnoreCase ) )
        {
            monitor.Error( $"No <Project> root element in '{project}'." );
            return false;
        }
        bool hasError = false;
        using( monitor.OnError( () => hasError = true ) )
        using( var editor = new SourceCodeEditor( r.SourceCode ) )
        {
            if( !edit( editor, root ) || hasError ) return false;
        }
        File.WriteAllText( project, r.SourceCode.ToString() );
        return true;
    }

    // Reads a project file with the XML language (null on error).
    static SourceCode? ReadProject( IActivityMonitor monitor, NormalizedPath project )
    {
        var r = new XmlAnalyzer().TryParse( monitor, File.ReadAllText( project ) );
        if( r == null ) monitor.Error( $"Unable to parse '{project}'." );
        return r?.SourceCode;
    }

    /// <summary>
    /// The file-based app that CKli runs in the "Deployment" folder and that calls <see cref="RunAsync(string[])"/>: its
    /// <c>//ck-package Name@Version</c> lines give the versions of the packages that the deployments add to their Apps,
    /// and of the engines that they require and that the Builder doesn't reference.
    /// </summary>
    public const string ScriptFileName = "GenerateAssets.cs";

    // "//ck-package Name@Version": a line comment ("dotnet" ignores it, nothing is restored for the script), a first class
    // reference for CKli (it orders the builds, is upgraded to the World's version and triggers a build).
    [GeneratedRegex( @"^[ \t]*//ck-package[ \t]+(?<id>[^@\s]+)(?:@(?<version>[^\s]*))?[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant )]
    private static partial Regex CKPackageDirective();

    /// <summary>
    /// Reads the <c>//ck-package Name@Version</c> lines of the script: the versions of the packages that the deployments
    /// add to their Apps. A missing script gives no version; a line without version is an error.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="script">The path of the script.</param>
    /// <returns>The versions by package identifier, or null on error.</returns>
    internal static Dictionary<string, string>? ReadPackageVersions( IActivityMonitor monitor, NormalizedPath script )
    {
        var result = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
        if( !File.Exists( script ) ) return result;
        bool success = true;
        foreach( Match m in CKPackageDirective().Matches( File.ReadAllText( script ) ) )
        {
            var id = m.Groups["id"].Value;
            var v = m.Groups["version"];
            if( !v.Success || v.Length == 0 )
            {
                monitor.Error( $"Invalid '//ck-package {id}' in '{script}': a version is required ('//ck-package {id}@<version>')." );
                success = false;
            }
            else if( result.TryGetValue( id, out var other ) && other != v.Value )
            {
                monitor.Error( $"'{script}' has two versions of '{id}': '{other}' and '{v.Value}'." );
                success = false;
            }
            else result[id] = v.Value;
        }
        return success ? result : null;
    }

    /// <summary>
    /// Writes the wrapper project of an App to which a deployment adds packages, in the folder that
    /// <see cref="CentralDeployment.GetAppProjectFolder"/> gives (named like the original ".App" folder: the BinPath of the
    /// App is named after it): it references the original ".App" project and the added packages, and copies them to its
    /// output, so that the Builder sees both. Its own assembly has no code: the engine ignores it.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="deployment">The deployment.</param>
    /// <param name="app">The deployed App.</param>
    /// <param name="appProject">The original ".App" project.</param>
    /// <param name="folder">The folder of the wrapper.</param>
    /// <param name="packages">The packages that the deployment adds to the App.</param>
    /// <param name="packageVersions">The versions of the <c>//ck-package</c> lines of the script.</param>
    /// <returns>The wrapper project, or null on error.</returns>
    internal static NormalizedPath? WriteWrapperProject( IActivityMonitor monitor,
                                                        CentralDeployment deployment,
                                                        CentralApp app,
                                                        NormalizedPath appProject,
                                                        NormalizedPath folder,
                                                        IReadOnlyList<string> packages,
                                                        IReadOnlyDictionary<string, string> packageVersions )
    {
        bool success = true;
        // The packages of an App are the references of its project: the added packages are references of the wrapper
        // project (with the original App project), the engine discovers them in its folder.
        var references = new List<(string Id, string Version)>();
        foreach( var p in packages )
        {
            if( packageVersions.TryGetValue( p, out var v ) ) references.Add( (p, v) );
            else
            {
                monitor.Error( $"The deployment '{deployment.Name}' adds the package '{p}' to the {app}, but the script '{ScriptFileName}' has no '//ck-package {p}@<version>' line: the version of an added package is the one of the World (CKli upgrades the line)." );
                success = false;
            }
        }
        var appCode = ReadProject( monitor, appProject );
        if( appCode == null ) return null;
        var targetFramework = appCode.SelectXmlElements( "Project/PropertyGroup/TargetFramework", StringComparison.OrdinalIgnoreCase )
                                     .Select( e => e.Text )
                                     .FirstOrDefault( f => f.Length > 0 );
        if( targetFramework == null )
        {
            monitor.Error( $"No <TargetFramework> in '{appProject}': the wrapper project of the {app} targets the framework of its \".App\" project." );
            success = false;
        }
        if( !success ) return null;
        var project = folder.AppendPart( folder.LastPart + CentralDeployment.WrapperProjectSuffix + ".csproj" );
        Directory.CreateDirectory( folder );
        // A previous wrapper of another name (the outputs and the caches of the incremental builds are kept).
        foreach( var f in Directory.GetFiles( folder ) )
        {
            if( !_keptFiles.Contains( Path.GetFileName( f ), StringComparer.OrdinalIgnoreCase ) && f != project.Path.Replace( '/', Path.DirectorySeparatorChar ) ) File.Delete( f );
        }
        var nl = Environment.NewLine;
        var text = new System.Text.StringBuilder();
        // An XML comment only forbids "--": the names are written as they are.
        text.Append( "<!-- Written by CK.AppDeployment: the " ).Append( app.ToString().Replace( "--", "- -" ) )
            .Append( " and the packages that the deployment '" ).Append( deployment.Name.Replace( "--", "- -" ) ).Append( "' adds to it. -->" ).Append( nl )
            .Append( "<Project Sdk=\"Microsoft.NET.Sdk\">" ).Append( nl )
            .Append( "  <PropertyGroup>" ).Append( nl )
            .Append( "    <TargetFramework>" ).Append( targetFramework ).Append( "</TargetFramework>" ).Append( nl )
            .Append( "    <IsPackable>false</IsPackable>" ).Append( nl )
            .Append( "    <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>" ).Append( nl )
            .Append( "  </PropertyGroup>" ).Append( nl )
            .Append( "  <ItemGroup>" ).Append( nl )
            .Append( "    <ProjectReference Include=\"" ).Append( Path.GetRelativePath( folder, appProject ) ).Append( "\" />" ).Append( nl );
        foreach( var (id, version) in references )
        {
            text.Append( "    <PackageReference Include=\"" ).Append( id ).Append( "\" Version=\"" ).Append( version ).Append( "\" />" ).Append( nl );
        }
        text.Append( "  </ItemGroup>" ).Append( nl ).Append( "</Project>" ).Append( nl );
        File.WriteAllText( project, text.ToString() );
        monitor.Info( $"Wrapper project '{project}' written: the {app} and '{references.Select( r => $"{r.Id}@{r.Version}" ).Concatenate( "', '" )}'." );
        return project;
    }

    /// <summary>
    /// Finds the engines that the closure of a restored project requires and doesn't have: the
    /// <see cref="RequiredEngineAttribute"/> of the runtime assemblies of its packages (read from their metadata, nothing
    /// is loaded), minus the libraries of the closure (an engine is a package or a project named after its assembly).
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="assetsFile">The "obj/project.assets.json" of the restored project.</param>
    /// <returns>The missing engines and the assemblies that require them, or null on error.</returns>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>>? FindMissingEngines( IActivityMonitor monitor, NormalizedPath assetsFile )
    {
        if( !File.Exists( assetsFile ) )
        {
            monitor.Error( $"No '{assetsFile}': the project is not restored." );
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse( File.ReadAllText( assetsFile ) );
            var root = doc.RootElement;
            var packageFolders = root.GetProperty( "packageFolders" ).EnumerateObject().Select( p => p.Name ).ToList();
            var libraries = root.GetProperty( "libraries" );
            // The target of the framework (the targets with a runtime identifier are "tfm/rid").
            var target = root.GetProperty( "targets" ).EnumerateObject().First( t => !t.Name.Contains( '/' ) ).Value;
            var present = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
            var required = new Dictionary<string, List<string>>( StringComparer.OrdinalIgnoreCase );
            foreach( var entry in target.EnumerateObject() )
            {
                present.Add( entry.Name.Substring( 0, entry.Name.IndexOf( '/' ) ) );
                if( !entry.Value.TryGetProperty( "type", out var type ) || type.GetString() != "package" ) continue;
                if( !entry.Value.TryGetProperty( "runtime", out var runtime ) ) continue;
                var path = libraries.GetProperty( entry.Name ).GetProperty( "path" ).GetString()!;
                foreach( var file in runtime.EnumerateObject().Select( f => f.Name ).Where( f => f.EndsWith( ".dll", StringComparison.OrdinalIgnoreCase ) ) )
                {
                    present.Add( Path.GetFileNameWithoutExtension( file ) );
                    var dll = packageFolders.Select( f => Path.Combine( f, path, file ) ).FirstOrDefault( File.Exists );
                    if( dll == null ) continue;
                    foreach( var engine in ReadRequiredEngines( dll ) )
                    {
                        if( !required.TryGetValue( engine, out var by ) ) required.Add( engine, by = [] );
                        by.Add( Path.GetFileNameWithoutExtension( file ) );
                    }
                }
            }
            return required.Where( kv => !present.Contains( kv.Key ) )
                           .ToDictionary( kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase );
        }
        catch( Exception ex )
        {
            monitor.Error( $"Unable to read the engines required by the packages of '{assetsFile}'.", ex );
            return null;
        }
    }

    // The names of the [assembly: RequiredEngine( "Name" )] of an assembly, from its metadata.
    static IEnumerable<string> ReadRequiredEngines( string dll )
    {
        using var pe = new System.Reflection.PortableExecutable.PEReader( File.OpenRead( dll ) );
        if( !pe.HasMetadata ) return [];
        var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader( pe );
        if( !md.IsAssembly ) return [];
        var result = new List<string>();
        foreach( var h in md.GetAssemblyDefinition().GetCustomAttributes() )
        {
            var a = md.GetCustomAttribute( h );
            if( a.Constructor.Kind != System.Reflection.Metadata.HandleKind.MemberReference ) continue;
            var parent = md.GetMemberReference( (System.Reflection.Metadata.MemberReferenceHandle)a.Constructor ).Parent;
            if( parent.Kind != System.Reflection.Metadata.HandleKind.TypeReference ) continue;
            var t = md.GetTypeReference( (System.Reflection.Metadata.TypeReferenceHandle)parent );
            if( !md.StringComparer.Equals( t.Name, nameof( RequiredEngineAttribute ) ) || !md.StringComparer.Equals( t.Namespace, "CK.Setup" ) ) continue;
            var blob = md.GetBlobReader( a.Value );
            if( blob.ReadUInt16() != 1 ) continue;
            var name = blob.ReadSerializedString();
            if( !string.IsNullOrWhiteSpace( name ) ) result.Add( name );
        }
        return result;
    }

    /// <summary>
    /// Restores a generated Builder and adds the engines that its closure misses (<see cref="AddEngineReferences"/>) until
    /// it misses none: an added engine can bring a package that requires another engine (CK.StObj.Runtime requires
    /// CK.StObj.Engine).
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="deployment">The deployment.</param>
    /// <param name="builderProject">The generated Builder project.</param>
    /// <param name="assetsFile">The "obj/project.assets.json" that the restore writes.</param>
    /// <param name="packageVersions">The versions of the <c>//ck-package</c> lines of the script.</param>
    /// <param name="restoreAsync">Restores the Builder: false on error (the error is logged).</param>
    /// <returns>The engines added, with their versions, or null on error.</returns>
    internal static async Task<IReadOnlyList<(string Id, string Version)>?> AddMissingEnginesAsync( IActivityMonitor monitor,
                                                                                                     CentralDeployment deployment,
                                                                                                     NormalizedPath builderProject,
                                                                                                     NormalizedPath assetsFile,
                                                                                                     IReadOnlyDictionary<string, string> packageVersions,
                                                                                                     Func<Task<bool>> restoreAsync )
    {
        var all = new List<(string Id, string Version)>();
        for(; ; )
        {
            if( !await restoreAsync().ConfigureAwait( false ) ) return null;
            var missing = FindMissingEngines( monitor, assetsFile );
            if( missing == null ) return null;
            if( missing.Count == 0 ) return all;
            var again = missing.Keys.FirstOrDefault( e => all.Any( a => a.Id.Equals( e, StringComparison.OrdinalIgnoreCase ) ) );
            if( again != null )
            {
                monitor.Error( $"The engine '{again}' is added to '{builderProject}' but its assembly is not in the restored closure." );
                return null;
            }
            if( !AddEngineReferences( monitor, deployment, builderProject, missing, packageVersions, out var added ) ) return null;
            all.AddRange( added );
        }
    }

    /// <summary>
    /// Adds to a generated Builder the engines that the packages of the deployment require and that its closure doesn't
    /// have (see <see cref="FindMissingEngines"/>), in a single group (a second call adds to it): their versions are the <c>//ck-package</c> lines of the script (a Model
    /// and its Engine may be in different repositories: the version of an engine is the one of the World).
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="deployment">The deployment.</param>
    /// <param name="builderProject">The generated Builder project.</param>
    /// <param name="missing">The missing engines and the assemblies that require them.</param>
    /// <param name="packageVersions">The versions of the <c>//ck-package</c> lines of the script.</param>
    /// <param name="added">The engines added, with their versions.</param>
    /// <returns>True on success, false on error.</returns>
    internal static bool AddEngineReferences( IActivityMonitor monitor,
                                              CentralDeployment deployment,
                                              NormalizedPath builderProject,
                                              IReadOnlyDictionary<string, IReadOnlyList<string>> missing,
                                              IReadOnlyDictionary<string, string> packageVersions,
                                              out IReadOnlyList<(string Id, string Version)> added )
    {
        added = [];
        if( missing.Count == 0 ) return true;
        bool success = true;
        var references = new List<(string Id, string Version)>();
        foreach( var (engine, by) in missing.OrderBy( kv => kv.Key, StringComparer.Ordinal ) )
        {
            if( packageVersions.TryGetValue( engine, out var v ) ) references.Add( (engine, v) );
            else
            {
                monitor.Error( $"The deployment '{deployment.Name}' needs the engine '{engine}' (required by '{by.Concatenate( "', '" )}'), but the script '{ScriptFileName}' has no '//ck-package {engine}@<version>' line: the version of an engine is the one of the World (CKli upgrades the line)." );
                success = false;
            }
        }
        if( !success ) return false;
        // The engines are added to the ItemGroup labeled by EnginesLabel (created at the end of the project).
        if( !EditProject( monitor, builderProject, ( editor, root ) =>
            {
                var group = root.ElementsNamed( "ItemGroup", StringComparison.OrdinalIgnoreCase )
                                .FirstOrDefault( g => g.GetAttribute( "Label", StringComparison.OrdinalIgnoreCase ) == EnginesLabel )
                            ?? editor.AddXmlElement( monitor, root, $"""
                                   <!-- The engines that the packages of the deployment '{deployment.Name.Replace( "--", "- -" )}' require (CK.AppDeployment). -->
                                   <ItemGroup Label="{EnginesLabel}" />
                                   """ );
                foreach( var (id, version) in references )
                {
                    if( group == null ) return false;
                    group = editor.AddXmlElement( monitor, group, $"""<PackageReference Include={XmlEncoding.QuoteAttributeValue( id )} Version={XmlEncoding.QuoteAttributeValue( version )} />""" )?.ParentElement;
                }
                return group != null;
            } ) )
        {
            return false;
        }
        monitor.Info( $"Engines added to '{builderProject}': '{references.Select( r => $"{r.Id}@{r.Version}" ).Concatenate( "', '" )}'." );
        added = references;
        return true;
    }

    // Re-targets the project references of a project copied from the source folder to the target one: on the copies when
    // the referenced project is copied, on the original otherwise.
    internal static bool RetargetProjectReferences( IActivityMonitor monitor,
                                                    NormalizedPath project,
                                                    NormalizedPath source,
                                                    NormalizedPath target,
                                                    IReadOnlyDictionary<string, NormalizedPath> copies )
    {
        return EditProject( monitor, project, ( editor, root ) =>
        {
            // An edit invalidates the elements: the n-th reference is read again after each one.
            for( int i = 0; ; ++i )
            {
                var reference = editor.Code.GetAllXmlElements()
                                           .Where( e => e.HasName( "ProjectReference", StringComparison.OrdinalIgnoreCase ) )
                                           .ElementAtOrDefault( i );
                if( reference == null ) return true;
                var include = reference.GetAttribute( "Include", StringComparison.OrdinalIgnoreCase );
                if( include == null ) continue;
                // MSBuild reads '\' and '/' in a project file, .NET outside Windows only '/': a reference written
                // on Windows ("..\X\X.csproj") must find its copy there too.
                var referenced = new NormalizedPath( Path.GetFullPath( Path.Combine( source, include.Replace( '\\', '/' ) ) ) );
                var actual = copies.TryGetValue( referenced, out var copy ) ? copy : referenced;
                if( !editor.SetXmlAttribute( monitor, reference, "Include", Path.GetRelativePath( target, actual ), StringComparison.OrdinalIgnoreCase ) )
                {
                    return false;
                }
            }
        } );
    }

    // The label of the ItemGroup of the engines added to a generated Builder.
    const string EnginesLabel = "Engines (CK.AppDeployment)";

    // The single ".csproj" of a project folder.
    static NormalizedPath? FindProject( IActivityMonitor monitor, NormalizedPath folder )
    {
        var projects = Directory.Exists( folder ) ? Directory.GetFiles( folder, "*.csproj" ) : [];
        if( projects.Length == 1 ) return projects[0];
        monitor.Error( $"A single '.csproj' is expected in '{folder}' ({projects.Length} found)." );
        return null;
    }

    // Copies the files that git tracks in a project folder (a host: without its "Properties"), the project references
    // re-targeted: on the copies when the referenced project is copied, on the original otherwise.
    static bool CopyProject( IActivityMonitor monitor,
                             NormalizedPath root,
                             NormalizedPath source,
                             NormalizedPath target,
                             IReadOnlyList<string> tracked,
                             IReadOnlyDictionary<string, NormalizedPath> copies,
                             bool isHost )
    {
        var prefix = source.RemovePrefix( root ).Path + '/';
        var files = tracked.Where( f => f.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) )
                           .Select( f => f.Substring( prefix.Length ) )
                           .Where( f => !isHost || !f.StartsWith( "Properties/", StringComparison.OrdinalIgnoreCase ) )
                           .ToList();
        if( files.Count == 0 )
        {
            monitor.Error( $"No file tracked by git in '{source}'." );
            return false;
        }
        Clean( target );
        foreach( var f in files )
        {
            var to = target.Combine( f );
            Directory.CreateDirectory( to.RemoveLastPart() );
            File.Copy( source.Combine( f ), to, overwrite: true );
            if( f.EndsWith( ".csproj", StringComparison.OrdinalIgnoreCase )
                && !f.Contains( '/' )
                && !RetargetProjectReferences( monitor, to, source, target, copies ) )
            {
                return false;
            }
        }
        monitor.Info( $"{files.Count} file(s) of '{source}' copied in '{target}'." );
        return true;

        // Deletes what a previous run copied, keeps the outputs and the caches of the incremental builds.
        static void Clean( NormalizedPath folder )
        {
            if( !Directory.Exists( folder ) ) return;
            foreach( var f in Directory.GetFiles( folder ) )
            {
                if( !_keptFiles.Contains( Path.GetFileName( f ), StringComparer.OrdinalIgnoreCase ) ) File.Delete( f );
            }
            bool isYarn = folder.LastPart.Equals( ".yarn", StringComparison.OrdinalIgnoreCase );
            foreach( var d in Directory.GetDirectories( folder ) )
            {
                var name = Path.GetFileName( d );
                if( _keptFolders.Contains( name, StringComparer.OrdinalIgnoreCase )
                    || (isYarn && _keptYarnFolders.Contains( name, StringComparer.OrdinalIgnoreCase )) )
                {
                    continue;
                }
                Clean( d );
            }
        }
    }

    // The CSemVer informational version of the build ("{version}/{sha}/{date}"): the commit being built is the HEAD of the
    // repository (CKli runs the script on the checked out build commit).
    static async Task<string?> GetInformationalVersionAsync( IActivityMonitor monitor, NormalizedPath root, string version )
    {
        var v = CSemVer.SVersion.TryParse( version );
        if( !v.IsValid )
        {
            monitor.Error( $"Invalid version '{version}': {v.ErrorMessage}" );
            return null;
        }
        var lines = new List<string>();
        if( await RunProcessAsync( monitor, "git", ["log", "-1", "--format=%H %ct"], root, output: lines ).ConfigureAwait( false ) != 0
            || lines.Count == 0 )
        {
            monitor.Error( $"'git log' failed in '{root}': the commit of the build is unknown." );
            return null;
        }
        var parts = lines[0].Split( ' ' );
        var date = DateTimeOffset.FromUnixTimeSeconds( long.Parse( parts[1], System.Globalization.CultureInfo.InvariantCulture ) ).UtcDateTime;
        return CSemVer.InformationalVersion.BuildInformationalVersion( v, parts[0], date );
    }

    // The files tracked by git, relative to the root ('/' separated).
    static async Task<IReadOnlyList<string>?> GetTrackedFilesAsync( IActivityMonitor monitor, NormalizedPath root )
    {
        var files = new List<string>();
        var code = await RunProcessAsync( monitor, "git", ["ls-files", "-z"], root, output: files ).ConfigureAwait( false );
        if( code != 0 )
        {
            monitor.Error( $"'git ls-files' failed in '{root}'." );
            return null;
        }
        return files.SelectMany( l => l.Split( '\0', StringSplitOptions.RemoveEmptyEntries ) ).ToList();
    }

    static async Task<int> RunProcessAsync( IActivityMonitor monitor, string fileName, IEnumerable<string> arguments, NormalizedPath workingDirectory, List<string>? output = null )
    {
        var info = new ProcessStartInfo( fileName )
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach( var a in arguments ) info.ArgumentList.Add( a );
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += ( _, e ) =>
        {
            if( e.Data == null ) return;
            if( output != null ) lock( output ) output.Add( e.Data );
            else monitor.ParallelLogger.Trace( e.Data );
        };
        process.ErrorDataReceived += ( _, e ) => { if( e.Data != null ) monitor.ParallelLogger.Warn( e.Data ); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync().ConfigureAwait( false );
        return process.ExitCode;
    }
}
