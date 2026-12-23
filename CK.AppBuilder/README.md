# CK.AppBuilder

Runs the CKomposable engine from a Builder: the "{Name}.Builder" project that manages the AppContext "Name" (its Apps
and the configurable real objects that they share), whose `Program.cs` is one line:

```csharp
return await CK.Setup.CKomposableAppBuilder.RunAsync();
```

The Builder reads its `ckonf.jsonc` (the Apps of its AppContext and its configurable real objects), computes the type
sets of its Apps, handles the configurable real objects and singletons (see below), runs the contributors of the
engines it references, applies the restrictions, then the engine (that reuses the analysis
of the assemblies), and writes the `appsettings.json` of the hosts: the `ckonf.jsonc`, its projections and the
contributors' contract are described in [the App builder model](https://github.com/signature-opensource/CK-ResourceSpace/blob/stable/CK.Engine.Configuration/AppBuilder/README.md)
(CK.Engine.Configuration). Without `ckonf.jsonc`, the `CKSetup.xml` of the Builder configures the engine.

**After a successful run, what the engines computed** (the `AppDescription` of each App, CK.Engine.Core: the Cris
commands and their handlers, for instance) is written next to the `appsettings.json` of each host: the JSON of its
sections in `architecture.json` (for the tools: the configurator reads it), their Markdown at the end of the
`architecture.md`, that is written then (`AppDescriptionFiles`). Both are deterministic (sections ordered by name, no
date, no path of the build machine): commit them with the `appsettings.json`. A failed run writes neither: the last
ones stay, as the generated code. A deployment's generated Builder writes them in the deployed host; the publication
copies the `architecture.md` only.

The engine receives the configuration of the AppContext as the Builder read it (`AppContextConfiguration.Configuration`:
the `ckonf.jsonc` without its `"$LOCK"`): its handlers read the Compile view of the configurable real objects and
singletons from it (`TryReadConfiguration` of CK.Engine.Core), and the whole model of a configurable real object for an action on the
external world at build time (`GenContext.TryReadBuildConfiguration`): the Builder gives the engine the development
secrets (none in the build of a deployment) and whether the build is a deployment build.

**The configurable real objects and singletons** (`[ConfigurableRealObject( "X" )]`: a root key `"X"` of the
`ckonf.jsonc`; `[ConfigurableSingleton( "X" )]`: a root key `"X"` of an App) are handled by one pass, before the
contributors (`ConfigurableTypeSections`):

- **Found and checked once:** the configurable types of each type set (`ConfigurableTypes.TryCollect` of
  CK.Engine.Configuration: their names, their specializations).
- **A real object is the AppContext's:** its section is read and validated with its most specialized type in the
  whole AppContext (the unified group: the leaves of the Apps are on one chain of specializations) and can't be
  `false`. Each App whose type set holds it receives `"X"`, at its root, with the keys of its own most specialized
  type (`AppContextConfiguration.ProjectRealObjects`). A root key of the `ckonf.jsonc` that is not a real object of an
  App is an error.
- **In each App, a section is declared from its model** (the real objects it received, its singletons: the model is
  the most specialized type of the App): it is read at start (a `"$LOCK"` can restrict it), the `[Compile]` values
  that it writes are burnt, and its secrets (a `ConfigurationSecretValue`), its values per deployment
  (`[ConfigurationPerDeployment]`) and its run values (`[Run]`: `ConfigurationRunValue.TryCollect` of
  CK.ConfigurationReader) are declared. Nothing is declared by hand.
- **The whole model is read and validated** (in a fleet App, the Compile view of a singleton only: its other values
  may hold the placeholders of the instances), and described in the `architecture.md` of the host ("The real objects",
  "The singletons": never a secret value).
- **The other root keys of an App are not judged:** the Builder trusts what it doesn't own (its host reads them). They
  are projected as they are and listed in the `architecture.md` ("The other root keys").

The host reads the same path, the root key `"X"`: the generated code gives the real object and the singleton their
start values (CK.Engine).

When the repository has a central configuration (a `ckonf.jsonc` at its git root), the Builder first writes its own
`ckonf.jsonc` from its AppContext in it (with the contributors' `IAppBuilderContributor.ProjectFromCentral`): a Builder
whose AppContext is not in its `"AppContexts"` (the Builder "{RootPath}/{Name}.Builder" manages the AppContext "Name")
is an error.

A Builder generated for a deployment (by [CK.AppDeployment](../CK.AppDeployment/README.md): its folder has a
`ckonf.deployment.json`) writes its `ckonf.jsonc` from the merged configuration of the deployment instead
(`AppBuilderContext.Deployment` is set), reads only the secrets of the Compile level (burnt, from the folder named by
the `CK_SECRETS_DIRECTORY` environment variable), and writes the manifest of each of its hosts
(`$StObjGen/Deployment.manifest`).

**The check of the configuration:** `dotnet run --property:CKAppBuilderRunAfterBuild=false --project X.Builder -- --check <file>` (`CKomposableAppBuilder.CheckArgument`; see below for the property)
runs the builder up to the restrictions (the projection, the real objects and the singletons, the contributors, the locks, the secrets and the
values per deployment of the deployments) and stops before the engine: no generated code, no database setup, no
`appsettings.json` of the hosts (the builder's own `ckonf.jsonc` and the merged files of the deployments are written, as
by every run). Its warnings and errors are written in the file, `{ "Success": false, "Entries": [ { "Level": "Error",
"Text": "..." } ] }`, and an error is a non zero exit code. The configurator checks the documents it saves with it.

A builder runs after its build (the `RunMeAfterBuild` target of `CK.AppBuilder.targets`): `-p:CKAppBuilderRunAfterBuild=false`
builds it without running it (the check builds it this way, then runs it with `--check`).

## The contributors

The builder finds the contributors (`[assembly: AppBuilderContributor( typeof( MyContributor ) )]`) in its own folder:
nothing to write in the "XXX.Builder" project. It runs them before the engine. Only the assemblies of the builder
(its `deps.json`) are read: a file left in the folder by an earlier build (a renamed project) is ignored.

- **A contributor is ordered like any resource group:** its `[Requires]` and `[RequiredBy]` (and their `[Optional...]`
  variants: an optional one is ignored when its target is not a contributor of the builder) are read by the reader of
  the ResourceSpace (`ResPackageRelationReader`). `[Children]`, `[Groups]` and `[Package]` are errors, and so is a
  cycle.
- **A constructor parameter is a requirement:** a contributor has one public constructor whose parameters are other
  contributors (an implicit `[Requires]`); they are created and run before it.

`AppBuilderContributors.Create( monitor, folder )` and `AppBuilderContributors.Run( monitor, context, contributors )` are
public for the tools that configure Apps as the build does without running it: the configurator's worker runs the
contributors of the packages of a profile on the `AppBuilderContext` of an App, to get its engine configuration (the
type sets of its clients). A contributor holds what it computes: such a tool finds their types once
(`AppBuilderContributors.FindTypes`) and creates new ones for each App (`AppBuilderContributors.Create( monitor, types )`).

## The engines

The engines that the models of the Apps require (their `[RequiredEngine]`, and the ones these engines require) must be
loadable from the builder's folder: the builder references them. The builder checks it as soon as the type sets of the
Apps are computed, before the contributors run (they and the restrictions of the configuration come from the engines),
and one error lists the missing ones with the models that require them (`CKEngine.CheckRequiredEngines`).
