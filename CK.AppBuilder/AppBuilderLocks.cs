using CK.Core;
using CK.TypeSet;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace CK.Setup;

/// <summary>
/// Applies the restrictions of the configuration (see <see cref="AppContextConfiguration.ApplyLocks"/>) once the
/// contributors have contributed: the <c>"$LOCK"</c> of the "ckonf.jsonc" and the <see cref="ConfigurationLockAttribute"/>
/// of the configurable types of each App, in the sections of the type (its configurable name, unless a contributor
/// resolves them: <see cref="IAppBuilderContributor.ResolveSections"/>). The sections of the configurable real objects
/// and singletons are already declared, from their models (<see cref="ConfigurableTypeSections"/>). Then checks the secrets
/// (<see cref="AppContextConfiguration.CheckSecrets"/>) with the secrets of the models of the same types read in anchors
/// (<see cref="IAppBuilderContributor.ResolveModel"/>: their <see cref="ConfigurationSecretValue"/> properties) and applies
/// what their code says (<see cref="AppContextConfiguration.ApplySecretDeclarations"/>: the optional handles, the templates
/// of the development defaults), and the
/// values per deployment of the deployments of the solution (<see cref="CentralDeployment.CheckPerDeployment"/>) with
/// their <see cref="ConfigurationPerDeploymentAttribute"/> (on the type, or on a property of its model). The kinds of
/// anchors that the contributors declare (<see cref="IAppBuilderContributor.SectionKinds"/>) are declared in every App
/// first: a restriction that names another kind is an error. The build of a deployment writes the manifests of its
/// hosts instead (<see cref="AppContextConfiguration.WriteDeploymentManifests"/>).
/// </summary>
static class AppBuilderLocks
{
    public static bool Run( IActivityMonitor monitor,
                            AppContextConfiguration configuration,
                            BinPathTypeGroup.Result sets,
                            IReadOnlyList<IAppBuilderContributor> contributors,
                            BuildSecrets? buildSecrets = null,
                            CentralConfiguration? central = null,
                            NormalizedPath builderFolder = default,
                            IReadOnlyList<CentralDeployment>? deployments = null,
                            CentralDeployment? deployment = null )
    {
        using var _ = monitor.OpenInfo( "Applying the configuration restrictions." );
        var kinds = contributors.SelectMany( c => c.SectionKinds ).ToList();
        foreach( var a in configuration.Apps ) a.DeclareKnownSectionKinds( kinds );
        var byApp = new Dictionary<AppConfiguration, List<PackageConfigurationLock>>();
        var secretsByApp = new Dictionary<AppConfiguration, List<PackageConfigurationSecret>>();
        var perDeploymentByApp = new Dictionary<AppConfiguration, List<PackageConfigurationPerDeployment>>();
        bool success = true;
        foreach( var g in sets.Groups )
        {
            if( g.IsUnifiedPure ) continue;
            var apps = configuration.Apps.Where( a => g.Configurations.Contains( a.BinPathConfiguration ) ).ToList();
            foreach( var t in g.ConfigurableTypes )
            {
                var locks = t.Type.GetCustomAttributes<ConfigurationLockAttribute>( inherit: false ).ToList();
                var perDeployment = t.Type.GetCustomAttributes<ConfigurationPerDeploymentAttribute>( inherit: false ).Select( p => p.Path ).ToList();
                var secrets = new List<ConfigurationSecretPath>();
                // The model of a type read in anchors: its secrets and its values per deployment, in the anchors of its kind.
                if( contributors.Select( c => c.ResolveModel( t.Type ) ).FirstOrDefault( m => m != null ) is { } model )
                {
                    if( !ConfigurationModelDescription.TryGet( model.Model, out var description, out var error ) )
                    {
                        monitor.Error( $"Invalid configuration model '{model.Model.ToCSharpName()}' of '{t.CSharpName}'. {error}" );
                        success = false;
                        continue;
                    }
                    secrets.AddRange( description.GetSecrets().Select( s => s with { Path = $"{model.Kind}:{s.Path}" } ) );
                    perDeployment.AddRange( description.GetPerDeploymentPaths().Select( p => $"{model.Kind}:{p}" ) );
                }
                if( (locks.Count == 0 && secrets.Count == 0 && perDeployment.Count == 0) || !t.TryGetConfigurableType( monitor, out var attr ) || attr == null ) continue;
                // The Apps of a group share its configurable types (set before the contributors ran).
                var appTypes = apps.Count > 0 ? apps[0].ConfigurableTypes : g.ConfigurableTypes.Select( c => c.Type ).ToArray();
                var sections = contributors.Select( c => c.ResolveSections( t.Type, appTypes ) ).FirstOrDefault( s => s != null )?.ToArray()
                               ?? [attr.Name];
                if( sections.Length == 0 )
                {
                    monitor.Warn( $"The [ConfigurationLock], [ConfigurationPerDeployment] and the secrets of '{t.CSharpName}' apply to no section: the type has no owner in the App." );
                    continue;
                }
                foreach( var a in apps )
                {
                    if( !byApp.TryGetValue( a, out var list ) ) byApp.Add( a, list = new List<PackageConfigurationLock>() );
                    list.AddRange( locks.Select( l => new PackageConfigurationLock( t.CSharpName, sections, l ) ) );
                    if( !secretsByApp.TryGetValue( a, out var sList ) ) secretsByApp.Add( a, sList = new List<PackageConfigurationSecret>() );
                    sList.AddRange( secrets.Select( s => new PackageConfigurationSecret( t.CSharpName, sections, s.Path, s.IsOptional, s.DevDefault ) ) );
                    if( !perDeploymentByApp.TryGetValue( a, out var pList ) ) perDeploymentByApp.Add( a, pList = new List<PackageConfigurationPerDeployment>() );
                    pList.AddRange( perDeployment.Select( p => new PackageConfigurationPerDeployment( t.CSharpName, sections, p ) ) );
                }
            }
        }
        if( !success
            || !configuration.ApplyLocks( monitor, a => byApp.GetValueOrDefault( a ) ?? [], buildSecrets )
            || !configuration.CheckSecrets( monitor, a => secretsByApp.GetValueOrDefault( a ) ?? [] )
            // What the code says of the secrets: the optional handles, the templates of the development defaults.
            || !configuration.ApplySecretDeclarations( monitor, a => secretsByApp.GetValueOrDefault( a ) ?? [], deployment != null, central?.Domain ) )
        {
            return false;
        }
        if( deployment == null && (central == null || deployments == null || deployments.Count == 0) ) return true;
        // The values per deployment of the Apps of this builder.
        bool ok = true;
        var appKeys = new Dictionary<string, IReadOnlyList<(string Pattern, string Source)>>( StringComparer.OrdinalIgnoreCase );
        foreach( var a in configuration.Apps )
        {
            ok &= AppContextConfiguration.CollectPerDeploymentKeys( monitor, a, perDeploymentByApp.GetValueOrDefault( a ) ?? [], contributors, out var keys );
            appKeys[a.Name] = keys;
        }
        if( !ok ) return false;
        // The build of a deployment: the manifests of its hosts.
        if( deployment != null ) return configuration.WriteDeploymentManifests( monitor, deployment, appKeys );
        Throw.DebugAssert( central != null && deployments != null );
        using( monitor.OpenInfo( $"Checking the values per deployment of {deployments.Count} deployment(s)." ) )
        {
            foreach( var d in deployments )
            {
                ok &= d.CheckPerDeployment( monitor, central, central.FindAppContextOfBuilder( builderFolder )?.Name ?? "", appKeys );
            }
        }
        return ok;
    }
}
