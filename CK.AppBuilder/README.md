# CK.AppBuilder

Runs the CKomposable engine from a Builder: the "{Name}.Builder" project that manages the AppContext "Name" (its Apps
and the configurable real objects that they share), whose `Program.cs` is one line:

```csharp
return await CK.Setup.CKomposableAppBuilder.RunAsync();
```

The Builder reads its `ckonf.json` (the Apps of its AppContext and its configurable real objects), computes the type
sets of its Apps, projects the configurable real objects of the AppContext in the Apps that hold them (see below), runs the contributors of the engines it references, applies the restrictions (and burns
the `[Compile]` values of the singletons of each App, in its `"Singletons"`), then the engine (that reuses the analysis
of the assemblies), and writes the `appsettings.json` of the hosts: the `ckonf.json`, its projections and the
contributors' contract are described in [the App builder model](https://github.com/signature-opensource/CK-ResourceSpace/blob/stable/CK.Engine.Configuration/AppBuilder/README.md)
(CK.Engine.Configuration). Without `ckonf.json`, the `CKSetup.xml` of the Builder configures the engine.

The engine receives the configuration of the AppContext as the Builder read it (`AppContextConfiguration.Configuration`:
the `ckonf.json` without its `"$LOCK"`): its handlers read the Compile view of the configurable types from it
(`TryReadConfiguration` of CK.Engine.Core), and the whole model of a configurable real object for an action on the
external world at build time (`GenContext.TryReadBuildConfiguration`): the Builder gives the engine the development
secrets (none in the build of a deployment) and whether the build is a deployment build.

**The configurable real objects** (`[ConfigurableRealObject( "X" )]`, the `"RealObjects"` at the root of the
`ckonf.json`, see `RealObjectSections`): a key names a real object of the AppContext; each section is read and validated
with the most specialized type of the whole AppContext (the unified group: the leaves of the Apps are on one chain of
specializations) and can't be `false`; each App whose type set holds the real object receives `"RealObjects:X"` with the
keys of its own most specialized type (`AppContextConfiguration.ProjectRealObjects`), read at start (a `"$LOCK"` can
restrict it), its `[Compile]` values burnt, its secrets declared, and it is described in the `architecture.md` of the host
("The real objects"). The host reads the same path, `"RealObjects:X"`: the generated code gives the real object its start
values (CK.Engine).

When the repository has a central configuration (a `ckonf.json` at its git root), the Builder first writes its own
`ckonf.json` from its AppContext in it (with the contributors' `IAppBuilderContributor.ProjectFromCentral`): a Builder
whose AppContext is not in its `"AppContexts"` (the Builder "{RootPath}/{Name}.Builder" manages the AppContext "Name")
is an error.

A Builder generated for a deployment (by [CK.AppDeployment](../CK.AppDeployment/README.md): its folder has a
`ckonf.deployment.json`) writes its `ckonf.json` from the merged configuration of the deployment instead, never reads a
secret (`AppBuilderContext.Deployment` is set), and writes the `Deployment.json` manifest of each of its hosts.

**The check of the configuration:** `dotnet run --property:CKAppBuilderRunAfterBuild=false --project X.Builder -- --check <file>` (`CKomposableAppBuilder.CheckArgument`; see below for the property)
runs the builder up to the restrictions (the projection, the real objects, the contributors, the locks, the secrets and the
values per deployment of the deployments) and stops before the engine: no generated code, no database setup, no
`appsettings.json` of the hosts (the builder's own `ckonf.json` and the merged files of the deployments are written, as
by every run). Its warnings and errors are written in the file, `{ "Success": false, "Entries": [ { "Level": "Error",
"Text": "..." } ] }`, and an error is a non zero exit code. The configurator checks the documents it saves with it.

A builder runs after its build (the `RunMeAfterBuild` target of `CK.AppBuilder.targets`): `-p:CKAppBuilderRunAfterBuild=false`
builds it without running it (the check builds it this way, then runs it with `--check`).

## The contributors

The builder finds the contributors (`[assembly: AppBuilderContributor( typeof( MyContributor ) )]`) in its own folder:
nothing to write in the "XXX.Builder" project. It runs them before the engine.

- **A contributor is ordered like any resource group:** its `[Requires]` and `[RequiredBy]` (and their `[Optional...]`
  variants: an optional one is ignored when its target is not a contributor of the builder) are read by the reader of
  the ResourceSpace (`ResPackageRelationReader`). `[Children]`, `[Groups]` and `[Package]` are errors, and so is a
  cycle.
- **A constructor parameter is a requirement:** a contributor has one public constructor whose parameters are other
  contributors (an implicit `[Requires]`); they are created and run before it.

## The engines

The engines that the models of the Apps require (their `[RequiredEngine]`, and the ones these engines require) must be
loadable from the builder's folder: the builder references them. Before the run, the engine checks it and one error
lists the missing ones with the models that require them (`CKEngine.CheckRequiredEngines`).
