// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONTAINERSHELLEXECUTION001 // Guard Aspire's experimental shell argument rewrite.

using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.DocumentDB;
using Aspire.Hosting.Lifecycle;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding DocumentDB resources to an <see cref="IDistributedApplicationBuilder"/>.
/// </summary>
public static class DocumentDBBuilderExtensions
{
    private sealed class OpenTelemetryGatewayConfigurationAnnotation : IResourceAnnotation
    {
        public bool ServiceNameConfigured { get; set; }
        public bool ServiceVersionConfigured { get; set; }
        public bool EntrypointOwned { get; set; }
    }

    private enum GatewayConfigurationRequirement
    {
        NotConfigured,
        NotApplicable,
        Required,
    }

    /// <summary>
    /// The callbacks this package is allowed to own on a resource, and the ordered steps each one
    /// runs. See <see cref="EnsureTerminalGuard"/> for the contract.
    /// </summary>
    private sealed class TerminalGuardAnnotation : IResourceAnnotation
    {
        private readonly List<(int Rank, int Sequence, Action<TerminalCommandLineState> Step)> _commandLineSteps = [];
        private readonly List<Action<TerminalCommandLineState>> _commandLineValidations = [];
        private int _sequence;

        /// <summary>
        /// The command-line callback whose position in the annotation collection is what makes this
        /// guard terminal. The instance never changes, so Aspire's per-callback result cache
        /// survives every move.
        /// </summary>
        public CommandLineArgsCallbackAnnotation CommandLineCallback { get; set; } = null!;

        /// <summary>
        /// The container-runtime-arguments callback. It contributes nothing and exists only to be
        /// a checkpoint: Aspire never caches these, so it is the one piece of this package's code
        /// that is guaranteed to run on every container creation.
        /// </summary>
        public ContainerRuntimeArgsCallbackAnnotation RuntimeCheckpoint { get; set; } = null!;

        /// <summary>
        /// The manifest publishing callback. It is the publish counterpart of
        /// <see cref="RuntimeCheckpoint"/>: it verifies the cached terminal state while the
        /// resource is actually being serialized, then hands writing on to the callback it
        /// displaced.
        /// </summary>
        public ManifestPublishingCallbackAnnotation ManifestCheckpoint { get; set; } = null!;

        /// <summary>
        /// What the resource looked like when the command-line callback last produced a result, or
        /// <see langword="null"/> if it has not run yet.
        /// </summary>
        public TerminalConfigurationSeal? Seal { get; set; }

        public void AddCommandLineStep(int rank, Action<TerminalCommandLineState> step) =>
            _commandLineSteps.Add((rank, _sequence++, step));

        public void AddCommandLineValidation(Action<TerminalCommandLineState> validation) =>
            _commandLineValidations.Add(validation);

        public TerminalCommandLineState RunCommandLine(CommandLineArgsCallbackContext context)
        {
            var state = new TerminalCommandLineState(context);

            foreach (var (_, _, step) in _commandLineSteps.OrderBy(step => step.Rank).ThenBy(step => step.Sequence))
            {
                step(state);
            }

            foreach (var validation in _commandLineValidations)
            {
                validation(state);
            }

            return state;
        }

    }

    /// <summary>
    /// Everything the container's command depends on, as it stood when the command-line callback
    /// produced the result Aspire cached.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Aspire evaluates each callback annotation at most once per run and reuses the recorded
    /// result afterwards, so a callback that validated a configuration cannot notice the
    /// configuration changing behind it. Worse, the gatherer takes the <em>last</em> annotation's
    /// recorded result as the final argument list, so an annotation appended after a first
    /// evaluation does not merely reorder the command line - it replaces it, because the earlier
    /// annotations no longer write into the shared list at all.
    /// </para>
    /// <para>
    /// The seal is what makes that detectable. It is compared at the checkpoints that Aspire never
    /// caches, so the answer the wrapper gave is either still the answer or the resource is failed.
    /// </para>
    /// </remarks>
    private sealed record TerminalConfigurationSeal(
        System.Collections.Immutable.ImmutableArray<CommandLineArgsCallbackAnnotation> CommandLineCallbacks,
        System.Collections.Immutable.ImmutableArray<EnvironmentCallbackAnnotation> EnvironmentCallbacks,
        System.Collections.Immutable.ImmutableArray<ContainerRuntimeArgsCallbackAnnotation> RuntimeCallbacks,
        string? Entrypoint,
        bool ShellExecutionEnabled,
        DocumentDBEffectiveImage Image,
        TerminalCommandSeal Command);

    /// <summary>
    /// The fixed, non-secret-bearing part of the command result the terminal callback returned to
    /// Aspire's immutable cache.
    /// </summary>
    private sealed record TerminalCommandSeal(
        GatewayConfigurationRequirement GatewayRequirement,
        string? WrapperScript,
        string? ShellOption,
        bool ScriptIsSecondArgument,
        string? Delimiter,
        bool HasDuplicateWrapperScript);

    /// <summary>
    /// What one evaluation of the terminal command-line guard produced. Scoped to the evaluation
    /// rather than stored on an annotation, so a validation always judges the arguments its own
    /// steps built.
    /// </summary>
    private sealed class TerminalCommandLineState(CommandLineArgsCallbackContext context)
    {
        public CommandLineArgsCallbackContext Context { get; } = context;

        public IList<object> Args => Context.Args;

        /// <summary>
        /// The exact OpenTelemetry wrapper script instance this evaluation inserted, or
        /// <see langword="null"/> when the wrapper was not applied.
        /// </summary>
        public string? WrapperScript { get; set; }
    }

    /// <summary>
    /// Rank of the data-storage rules among the terminal guard's steps. Lowest in the package: the
    /// rule models the container entrypoint's own <c>--option value</c> grammar, so it has to see
    /// the caller's arguments as the entrypoint will, before the OpenTelemetry wrapper turns the
    /// list into a <c>/bin/bash -c</c> command line.
    /// </summary>
    private const int TerminalCommandLineDataStorageRank = 0;

    /// <summary>
    /// Rank of the OpenTelemetry gateway wrapper among the terminal guard's steps. It is the
    /// highest-ranked step in this package on purpose: the wrapper turns the argument list into a
    /// <c>/bin/bash -c</c> command line, so every step that reads arguments as the container
    /// entrypoint's own <c>--option value</c> grammar has to have run first.
    /// </summary>
    private const int TerminalCommandLineOpenTelemetryWrapperRank = 100;

    // default internal port is 10260.
    private const int DefaultContainerPort = 10260;
    // default PostgreSQL coordinator port inside the documentdb-local container.
    private const int DefaultPostgresContainerPort = 9712;
    private const string DefaultHealthCheckDatabaseName = "admin";
    private static readonly Version FirstGatewayTelemetryConfigurationVersion = new(0, 116, 0);
    private static readonly Version FirstPasswordFileVersion = new(1, 3, 0);

    private const string UserEnvVarName = "USERNAME";
    private const string PasswordEnvVarName = "PASSWORD";
    private const string PasswordFileEnvVarName = "PASSWORD_FILE";
    private const string LogLevelEnvVarName = "DOCUMENTDB_LOG_LEVEL";
    private const string LegacyLogLevelEnvVarName = "LOG_LEVEL";
    private const string InitDataEnvVarName = "INIT_DATA";
    private const string InitDataPathEnvVarName = "INIT_DATA_PATH";
    private const string SkipInitDataEnvVarName = "SKIP_INIT_DATA";
    private const string CertPathEnvVarName = "CERT_PATH";
    private const string KeyFileEnvVarName = "KEY_FILE";
    private const string EnableTelemetryEnvVarName = "ENABLE_TELEMETRY";
    private const string OtelMetricsEnabledEnvVarName = "OTEL_METRICS_ENABLED";
    private const string OtelExporterOtlpMetricsEndpointEnvVarName = "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT";
    private const string OtelExporterOtlpMetricsTimeoutEnvVarName = "OTEL_EXPORTER_OTLP_METRICS_TIMEOUT";
    private const string OtelMetricExportIntervalEnvVarName = "OTEL_METRIC_EXPORT_INTERVAL";
    private const string OtelServiceNameEnvVarName = "OTEL_SERVICE_NAME";
    private const string OtelServiceVersionEnvVarName = "OTEL_SERVICE_VERSION";
    private const string OwnerEnvVarName = "OWNER";
    private const string DataPathEnvVarName = "DATA_PATH";
    private const string DisableExtendedRumEnvVarName = "DISABLE_EXTENDED_RUM";
    private const string UsageTelemetryEnvVarName = "DOCUMENTDB_USAGE_TELEMETRY";
    private const string CreateUserEnvVarName = "CREATE_USER";
    private const string AllowExternalConnectionsEnvVarName = "ALLOW_EXTERNAL_CONNECTIONS";

    private const string PostgresEndpointLoggerCategory = "Aspire.Hosting.DocumentDB.WithPostgresEndpoint";
    private const string StorageLoggerCategory = "Aspire.Hosting.DocumentDB.Storage";

    private const string DefaultMountedDataPath = "/data";
    private const string InitDataMountPath = "/init_doc_db.d";
    private const string DefaultGatewayHome = "/home/documentdb/gateway";
    private const string PackagedGatewayConfigurationDirectory = "/etc/documentdb/gateway";
    private const string PackagedLayoutProbeScript = "/usr/share/documentdb/scripts/start_oss_server.sh";
    private const string PackagedLayoutProbeUtils = "/usr/share/documentdb/scripts/utils.sh";
    private const string GatewayEntrypointScriptPath = "/home/documentdb/gateway/scripts/emulator_entrypoint.sh";
    private const string GatewayConfigurationShell = "/bin/bash";
    private const string GatewayConfigurationShellCommandOption = "-c";
    private const string GatewayConfigurationShellArgumentZero = "--";

    /// <summary>
    /// Builds the wrapper script that makes the OpenTelemetry environment variables this package
    /// writes authoritative over the gateway's <c>SetupConfiguration.json</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The configuration directory is resolved exactly the way the image's own entrypoint resolves
    /// it: an explicit <c>CONFIG_DIR</c> first, then the packaged layout at
    /// <c>/etc/documentdb/gateway</c> when the scripts that layout is keyed on are present, then
    /// <c>$GATEWAY_HOME/pg_documentdb_gw</c> with the upstream <c>GATEWAY_HOME</c> default. Any
    /// other resolution would sanitize a file the gateway does not read.
    /// </para>
    /// <para>
    /// The scratch directory the sanitized copy is written to has to be outside <c>DATA_PATH</c>
    /// <em>and</em> outside the storage that backs it. Two container paths that do not contain one
    /// another can still be one directory — a bind mount of the same host directory at
    /// <c>/tmp</c> and at <c>/data</c>, or one named volume mounted twice — and a scratch
    /// directory created through the second window appears inside the data directory, which
    /// DocumentDB <c>0.116.0</c> refuses to initialise. The container path test stays in the
    /// script, because <c>DATA_PATH</c> can still be moved at runtime with <c>--data-path</c>; the
    /// backing test is decided here, where the mount table is known, and emitted as the exact set
    /// of data directories each candidate root cannot be used with. Named volumes can be compared
    /// exactly. Bind sources are resolved by the Docker daemon and may traverse unavailable
    /// symbolic links, so a bind-backed candidate is conservatively skipped for every bind-backed
    /// data path without consulting the local filesystem. Raw runtime mounts are rejected before
    /// container creation because they are absent from this table. See
    /// <see cref="BuildOpenTelemetryScratchRootAliases"/>.
    /// </para>
    /// <para>
    /// Single-line and brace-free on purpose. Publishers post-process container arguments: azd
    /// evaluates <c>{...}</c> in every argument as a manifest binding expression, so a shell
    /// <c>${VAR:-default}</c> is either passed through by luck or rejected outright, and a newline
    /// turns the rendered YAML scalar into a block scalar.
    /// </para>
    /// </remarks>
    private static string BuildOpenTelemetryGatewayConfigurationScript(
        IResource resource,
        OpenTelemetryGatewayConfigurationAnnotation configuration)
    {
        var aliases = BuildOpenTelemetryScratchRootAliases(resource);

        return
        "set -e; " +
        "c=\"$CONFIG_DIR\"; " +
        "if [ -z \"$c\" ]; then " +
            $"if [ -f \"{PackagedLayoutProbeScript}\" ] && [ -f \"{PackagedLayoutProbeUtils}\" ]; then " +
                $"c=\"{PackagedGatewayConfigurationDirectory}\"; " +
            "else " +
                "g=\"$GATEWAY_HOME\"; " +
                $"if [ -z \"$g\" ]; then g=\"{DefaultGatewayHome}\"; fi; " +
                "c=\"$g/pg_documentdb_gw\"; " +
            "fi; " +
        "fi; " +
        "s=\"$c/SetupConfiguration.json\"; " +
        "if [ ! -r \"$s\" ]; then echo \"aspire-documentdb -- gateway configuration $s is missing or unreadable\" >&2; exit 1; fi; " +
        "if ! command -v jq >/dev/null 2>&1; then echo \"aspire-documentdb -- jq is required to make the OpenTelemetry environment variables authoritative\" >&2; exit 1; fi; " +
        "if ! command -v realpath >/dev/null 2>&1; then echo \"aspire-documentdb -- realpath is required to keep the telemetry configuration outside DATA_PATH\" >&2; exit 1; fi; " +
        "d=\"$DATA_PATH\"; q=\"\"; " +
        "for a in \"$@\"; do " +
            "if [ \"$q\" = \"d\" ]; then d=\"$a\"; q=\"\"; continue; fi; " +
            "if [ \"$q\" = \"v\" ]; then q=\"\"; continue; fi; " +
            "case \"$a\" in " +
                "-d|--data-path) q=\"d\";; " +
                $"{string.Join('|', s_valueTakingEntrypointOptions.Order(StringComparer.Ordinal))}) q=\"v\";; " +
            "esac; " +
        "done; " +
        "if [ \"$q\" = \"d\" ]; then echo \"aspire-documentdb -- --data-path requires a value before telemetry configuration can be prepared\" >&2; exit 1; fi; " +
        $"if [ -z \"$d\" ]; then d=\"{DefaultMountedDataPath}\"; fi; " +
        "if ! d=\"$(realpath -m -- \"$d\" 2>/dev/null)\"; then echo \"aspire-documentdb -- DATA_PATH could not be canonicalized for the telemetry configuration\" >&2; exit 1; fi; " +
        "if [ \"$d\" = \"/\" ]; then echo \"aspire-documentdb -- no temporary directory can be safely separated from a root DATA_PATH\" >&2; exit 1; fi; " +
        "r=\"\"; " +
        (aliases.Length == 0 ? "" : "w=\"\"; ") +
        $"for y in {string.Join(' ', s_openTelemetryScratchRoots)}; do " +
            (aliases.Length == 0 ? "" : $"case \"$y|$d\" in {string.Join('|', aliases)}) w=1; continue;; esac; ") +
            "if ! x=\"$(realpath -m -- \"$y\" 2>/dev/null)\"; then continue; fi; " +
            "if [ ! -d \"$x\" ] || [ ! -w \"$x\" ]; then continue; fi; " +
            "case \"$x\" in \"$d\"|\"$d\"/*) continue;; esac; " +
            "case \"$d\" in \"$x\"|\"$x\"/*) continue;; esac; " +
            "r=\"$x\"; break; " +
        "done; " +
        (aliases.Length == 0
            ? "if [ -z \"$r\" ]; then echo \"aspire-documentdb -- no writable temporary directory is safely separated from DATA_PATH\" >&2; exit 1; fi; "
            : "if [ -z \"$r\" ]; then " +
                "if [ -n \"$w\" ]; then " +
                    "echo \"aspire-documentdb -- every temporary directory aliases DATA_PATH storage or cannot be proven independent of it, so the telemetry configuration cannot be kept out of it\" >&2; " +
                "else " +
                    "echo \"aspire-documentdb -- no writable temporary directory is safely separated from DATA_PATH\" >&2; " +
                "fi; " +
                "exit 1; " +
            "fi; ") +
        "if ! o=\"$(mktemp -d \"$r/aspire-documentdb-otel.XXXXXX\")\"; then echo \"aspire-documentdb -- could not create the temporary gateway configuration\" >&2; exit 1; fi; " +
        $"jq '{BuildOpenTelemetryGatewayConfigurationFilter(configuration)}' \"$s\" >\"$o/SetupConfiguration.json\"; " +
        "export CONFIG_DIR=\"$o\"; " +
        $"exec {GatewayEntrypointScriptPath} \"$@\"";
    }

    /// <summary>
    /// The scratch roots the wrapper will try, in order. Each has to exist, be writable, be
    /// outside <c>DATA_PATH</c> as a container path, and be backed by storage that is not the
    /// storage <c>DATA_PATH</c> is on.
    /// </summary>
    private static readonly string[] s_openTelemetryScratchRoots = ["/tmp", "/var/tmp", "/dev/shm"];

    /// <summary>
    /// Where a volume-backed container path lives: a named volume plus the part of the path below
    /// its mount point. Bind mounts retain only their type because their physical source cannot be
    /// proven from a host path string.
    /// </summary>
    /// <remarks>
    /// A bind source is resolved by the Docker daemon, which may be remote and may traverse
    /// symbolic links that do not exist on the model-building or publishing machine. Therefore two
    /// bind-backed paths are conservatively treated as potentially aliased regardless of how their
    /// source strings differ. Named-volume identity is daemon-independent and can still be compared
    /// exactly: the container reads that subdirectory on its own case-sensitive filesystem.
    /// </remarks>
    private readonly record struct MountBackingRegion(ContainerMountType Type, string Source, string Subpath);

    /// <summary>
    /// For every scratch root that some mount backs, the canonical <c>DATA_PATH</c> values that
    /// would put the wrapper's scratch directory on the same storage as the data directory,
    /// rendered as quoted <c>case</c> patterns over <c>"$y|$d"</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A candidate root that no mount covers lives in the container's own filesystem and cannot
    /// alias anything the container path test does not already catch, so it contributes nothing
    /// and the emitted script is exactly the one a resource with no mounts gets.
    /// </para>
    /// <para>
    /// The data directory is only known at runtime — <c>DATA_PATH</c> can be a deferred value and
    /// <c>--data-path</c> can move it again — but the mount table is known here, so the answer is
    /// expressed as the set of data directories each candidate is incompatible with rather than as
    /// a decision. Named volumes can be compared exactly. Bind paths cannot: when both the
    /// candidate and a possible data path are bind-backed, that candidate is skipped because the
    /// Docker daemon may resolve lexically different sources through a symbolic link to the same
    /// directory. This is deliberately independent of the local filesystem so run and publish
    /// produce the same command for a remote daemon. Two shapes otherwise produce that set: a
    /// mount whose whole region falls inside the candidate's region, which makes every path under
    /// that mount an alias; and a mount whose region contains the candidate's, which makes the one
    /// path that lands on the candidate's region an alias, together with everything under it and
    /// each of its ancestors down to the mount point — a data directory above the scratch region
    /// contains it just as surely as one inside it.
    /// </para>
    /// <para>
    /// Anonymous volumes are left out: nothing else can be mounted from one, so a candidate and a
    /// data directory on the same anonymous volume are the same container path subtree, which the
    /// script's own test already refuses.
    /// </para>
    /// </remarks>
    private static System.Collections.Immutable.ImmutableArray<string> BuildOpenTelemetryScratchRootAliases(IResource resource)
    {
        var mounts = resource.Annotations.OfType<ContainerMountAnnotation>()
            .Select(mount => (Mount: mount, Target: ResolveMountTarget(mount)))
            .Where(entry => entry.Target is not null && entry.Mount.Source is not null)
            .Select(entry => (entry.Mount, Target: entry.Target!))
            .ToList();

        if (mounts.Count == 0)
        {
            return [];
        }

        var patterns = new List<string>();

        foreach (var candidate in s_openTelemetryScratchRoots)
        {
            // The most specific mount wins, exactly as the kernel resolves it. Duplicate targets
            // are a configuration the storage rules refuse in their own right; here they are all
            // taken into account, because either of them could be the one that supplies the root.
            var depth = -1;
            var forbidden = new SortedSet<string>(StringComparer.Ordinal);

            foreach (var (mount, target) in mounts)
            {
                if (!BacksContainerPath(target, candidate) || target.Length < depth)
                {
                    continue;
                }

                if (target.Length > depth)
                {
                    depth = target.Length;
                    forbidden.Clear();
                }

                var candidateRegion = DescribeMountBackingRegion(mount, target, candidate);

                foreach (var (other, otherTarget) in mounts)
                {
                    if (candidateRegion.Type == ContainerMountType.BindMount &&
                        other.Type == ContainerMountType.BindMount)
                    {
                        // There is no daemon-independent proof that two bind source spellings are
                        // physically disjoint. The remote daemon may resolve either through an
                        // ancestor or a symbolic link that is absent on this machine.
                        AddForbiddenDataPathAndAncestors(
                            forbidden,
                            candidate,
                            otherTarget,
                            withDescendants: true);
                        continue;
                    }

                    var otherRegion = DescribeMountBackingRegion(other, otherTarget, otherTarget);

                    if (TryGetRegionSubpath(candidateRegion, otherRegion, out _))
                    {
                        // Everything the other mount supplies is inside the candidate's region,
                        // and a DATA_PATH above the mount point contains that alias too.
                        AddForbiddenDataPathAndAncestors(
                            forbidden,
                            candidate,
                            otherTarget,
                            withDescendants: true);
                        continue;
                    }

                    if (!TryGetRegionSubpath(otherRegion, candidateRegion, out var delta))
                    {
                        continue;
                    }

                    // The candidate's region is one directory below the other mount's. That exact
                    // container path is the alias, and so is anything under it - and so is every
                    // directory between the mount point and it, which would contain it.
                    AddForbiddenDataPathAndAncestors(
                        forbidden,
                        candidate,
                        otherTarget,
                        withDescendants: false);

                    var path = otherTarget;
                    foreach (var segment in delta.Split('/', StringSplitOptions.RemoveEmptyEntries))
                    {
                        AddForbiddenDataPath(forbidden, candidate, path, withDescendants: false);
                        path += "/" + segment;
                    }

                    AddForbiddenDataPath(forbidden, candidate, path, withDescendants: true);
                }
            }

            patterns.AddRange(forbidden);
        }

        return [.. patterns];
    }

    /// <summary>
    /// Records a mounted alias and every container directory above it, because DATA_PATH contains
    /// the alias when it names any such ancestor.
    /// </summary>
    private static void AddForbiddenDataPathAndAncestors(
        SortedSet<string> forbidden,
        string candidate,
        string dataPath,
        bool withDescendants)
    {
        AddForbiddenDataPath(forbidden, candidate, dataPath, withDescendants);

        var ancestor = dataPath;
        while (true)
        {
            var separator = ancestor.LastIndexOf('/');
            if (separator <= 0)
            {
                break;
            }

            ancestor = ancestor[..separator];
            AddForbiddenDataPath(forbidden, candidate, ancestor, withDescendants: false);
        }
    }

    /// <summary>
    /// Records a data directory the candidate root cannot be used with, unless the script's own
    /// container-path test already refuses that pair.
    /// </summary>
    /// <remarks>
    /// A data directory at or below the candidate root — and, with
    /// <paramref name="withDescendants"/>, everything below it — is already excluded at runtime by
    /// <c>case "$d" in "$x"|"$x"/*</c>, whatever storage backs either of them. Emitting it again
    /// would only make the wrapper report an aliasing problem where the plain container-path rule
    /// is the reason.
    /// </remarks>
    private static void AddForbiddenDataPath(
        SortedSet<string> forbidden,
        string candidate,
        string dataPath,
        bool withDescendants)
    {
        if (BacksContainerPath(candidate, dataPath))
        {
            return;
        }

        forbidden.Add(QuoteScratchAliasPattern(candidate, dataPath));

        if (withDescendants)
        {
            forbidden.Add(QuoteScratchAliasPattern(candidate, dataPath) + "/*");
        }
    }

    /// <summary>
    /// The region <paramref name="path"/> occupies, given that <paramref name="mount"/> lands on
    /// <paramref name="mountTarget"/> and supplies it.
    /// </summary>
    private static MountBackingRegion DescribeMountBackingRegion(
        ContainerMountAnnotation mount,
        string mountTarget,
        string path)
    {
        var subpath = path.Length == mountTarget.Length ? string.Empty : path[(mountTarget.Length + 1)..];

        return mount.Type == ContainerMountType.BindMount
            ? new(ContainerMountType.BindMount, string.Empty, string.Empty)
            : new(ContainerMountType.Volume, mount.Source!, subpath);
    }

    /// <summary>
    /// Whether <paramref name="inner"/> is inside — or is — <paramref name="outer"/>, and if so
    /// how far below it, as a <c>/</c>-separated relative path.
    /// </summary>
    private static bool TryGetRegionSubpath(MountBackingRegion outer, MountBackingRegion inner, out string subpath)
    {
        subpath = string.Empty;

        if (outer.Type != ContainerMountType.Volume ||
            inner.Type != ContainerMountType.Volume)
        {
            return false;
        }

        if (!string.Equals(outer.Source, inner.Source, StringComparison.Ordinal))
        {
            return false;
        }

        if (outer.Subpath.Length == 0)
        {
            subpath = inner.Subpath;
            return true;
        }

        if (string.Equals(outer.Subpath, inner.Subpath, StringComparison.Ordinal))
        {
            return true;
        }

        if (inner.Subpath.Length <= outer.Subpath.Length ||
            inner.Subpath[outer.Subpath.Length] != '/' ||
            !inner.Subpath.StartsWith(outer.Subpath, StringComparison.Ordinal))
        {
            return false;
        }

        subpath = inner.Subpath[(outer.Subpath.Length + 1)..];
        return true;
    }

    /// <summary>
    /// One <c>case</c> pattern matching the literal candidate root and data directory pair, as a
    /// quoted shell word so that a path containing a glob character matches only itself.
    /// </summary>
    private static string QuoteScratchAliasPattern(string candidate, string dataPath) =>
        "\"" + EscapeShellDoubleQuoted(candidate) + "|" + EscapeShellDoubleQuoted(dataPath) + "\"";

    private static string EscapeShellDoubleQuoted(string value)
    {
        var escaped = new System.Text.StringBuilder(value.Length);

        foreach (var character in value)
        {
            if (character is '\\' or '"' or '$' or '`')
            {
                escaped.Append('\\');
            }

            escaped.Append(character);
        }

        return escaped.ToString();
    }

    /// <summary>
    /// Builds the <c>jq</c> filter that removes exactly the <c>SetupConfiguration.json</c> keys
    /// this package's environment variables have to win over, and nothing else.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <c>TelemetryOptions.Metrics</c> object is removed whole, not key by key, because this
    /// API owns the metrics signal end to end. Any surviving key re-pins that setting ahead of
    /// the documented environment precedence - the
    /// <c>OtlpEndpoint: http://localhost:4317</c> shipped through <c>1.2.0</c> would beat
    /// <c>OTEL_EXPORTER_OTLP_METRICS_ENDPOINT</c> and <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> and
    /// export metrics into the container itself - and enumerating the keys individually would
    /// silently leave any field a later gateway release adds authoritative over the environment.
    /// From <c>1.3.0</c> only a custom configuration needs this object removed.
    /// </para>
    /// <para>
    /// Metrics and tracing share the service identity. Removing <c>ServiceName</c> would let an
    /// ambient <c>OTEL_SERVICE_NAME</c> rename both signals. Remove each identity key only if
    /// the caller supplied the corresponding parameter. Leave <c>TelemetryOptions.Tracing</c> intact.
    /// </para>
    /// </remarks>
    private static string BuildOpenTelemetryGatewayConfigurationFilter(
        OpenTelemetryGatewayConfigurationAnnotation configuration)
    {
        var paths = new List<string> { ".TelemetryOptions.Metrics" };

        if (configuration.ServiceNameConfigured)
        {
            paths.Add(".TelemetryOptions.ServiceName");
        }

        if (configuration.ServiceVersionConfigured)
        {
            paths.Add(".TelemetryOptions.ServiceVersion");
        }

        return $"del({string.Join(", ", paths)})";
    }

    /// <summary>
    /// Adds a DocumentDB resource to the application model. A container is used for local development.
    /// </summary>
    /// <remarks>
    /// This resource includes a built-in health check. When this resource is referenced as a dependency
    /// using the <see cref="ResourceBuilderExtensions.WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/>
    /// extension method then the dependent resource will wait until the DocumentDB server responds to ping.
    /// This version of the package defaults to the <inheritdoc cref="DocumentDBContainerImageTags.Tag"/> tag of the <inheritdoc cref="DocumentDBContainerImageTags.Image"/> container image.
    /// From <c>v1.0-0</c> that image sends usage telemetry by default; see <see cref="WithoutUsageTelemetry"/>.
    /// From <c>1.3.0</c> each start reapplies the configured password to the managed user,
    /// including on a persisted volume. Use <see cref="WithoutUserCreation"/> with the
    /// existing credentials to leave that user's password alone.
    /// The official image is pulled on every start (<see cref="ImagePullPolicy.Always"/>), because upstream
    /// rebuilds a published tag in place to ship security fixes; call
    /// <see cref="ContainerResourceBuilderExtensions.WithImagePullPolicy{T}(IResourceBuilder{T}, ImagePullPolicy)"/>
    /// to change that. A custom image or a Dockerfile build keeps the container runtime's default.
    /// </remarks>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <param name="port">The host port for DocumentDB.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <example>
    /// <code>
    /// var server = builder.AddDocumentDB("documentdb", port: 10260);
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> AddDocumentDB(this IDistributedApplicationBuilder builder, [ResourceName] string name, int? port)
        => AddDocumentDB(builder, name, port, null, null);

    /// <summary>
    /// <inheritdoc cref="AddDocumentDB(IDistributedApplicationBuilder, string, int?)"/>
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <param name="port">The host port for DocumentDB.</param>
    /// <param name="userName">
    /// The server user name, defaulting to <c>admin</c>. The image validates the name at startup.
    /// Avoid <c>public</c> and <c>none</c>. The <c>1.2.0</c> server rejects built-in role
    /// names such as <c>root</c>, <c>readWrite</c>, <c>backup</c> or <c>dbOwner</c> during
    /// user creation. From <c>1.3.0</c> the image rejects them before starting PostgreSQL.
    /// For an existing user named after a built-in role, use <see cref="WithoutUserCreation"/>
    /// and supply the stored credentials.
    /// </param>
    /// <param name="password">
    /// The server password, generated when omitted. Through <c>1.2.0</c> an existing user keeps
    /// its password. From <c>1.3.0</c> the image requires a single line of UTF-8 text without
    /// control characters and reapplies it on each start unless <see cref="WithoutUserCreation"/>
    /// is set. This method supplies <c>PASSWORD</c> for the image and uses the same parameter
    /// for connection strings. Use a secret parameter here. The image rejects <c>PASSWORD_FILE</c>
    /// and <c>--password-file</c> when <c>PASSWORD</c> is supplied.
    /// </param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <example>
    /// <code>
    /// // Minimal usage with generated credentials:
    /// var server = builder.AddDocumentDB("documentdb");
    /// var database = server.AddDatabase("mydb");
    ///
    /// // With custom credentials:
    /// var user = builder.AddParameter("db-user");
    /// var pass = builder.AddParameter("db-pass", secret: true);
    /// var securedServer = builder.AddDocumentDB("documentdb", userName: user, password: pass);
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> AddDocumentDB(this IDistributedApplicationBuilder builder,
        string name,
        int? port = null,
        IResourceBuilder<ParameterResource>? userName = null,
        IResourceBuilder<ParameterResource>? password = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var passwordParameter = password?.Resource ?? ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder, $"{name}-password", special: false);

        var DocumentDBContainer = new DocumentDBServerResource(name, userName?.Resource, passwordParameter);

        // Upstream rebuilds a tag in place for security fixes; only a fresh pull picks them up.
        var defaultPullPolicy = new ContainerImagePullPolicyAnnotation { ImagePullPolicy = ImagePullPolicy.Always };
        DocumentDBContainer.DefaultImagePullPolicy = defaultPullPolicy;

        // One hook per application, however many DocumentDB resources it has: the hook walks the
        // model rather than closing over a resource. See DocumentDBImageSealLifecycleHook.
#pragma warning disable CS0618 // The lifecycle-hook phase has no eventing equivalent that runs after every BeforeStartEvent subscriber.
        builder.Services.TryAddLifecycleHook<DocumentDBImageSealLifecycleHook>();
#pragma warning restore CS0618

        string? connectionString = null;

        builder.Eventing.Subscribe<ConnectionStringAvailableEvent>(DocumentDBContainer, async (@event, ct) =>
        {
            connectionString = await DocumentDBContainer.ConnectionStringExpression.GetValueAsync(ct).ConfigureAwait(false)
                ?? throw new DistributedApplicationException($"ConnectionStringAvailableEvent was published for the '{DocumentDBContainer.Name}' resource but the connection string was null.");
        });

        var healthCheckKey = $"{name}_check";
        // Use a database-scoped check so the MongoDB health check package executes a ping command.
        IMongoDatabase? database = null;
        builder.Services.AddHealthChecks()
            .AddMongoDb(
                _ => database ??=
                    new MongoClient(connectionString ?? throw new InvalidOperationException("Connection string is unavailable"))
                        .GetDatabase(DefaultHealthCheckDatabaseName),
                name: healthCheckKey);

        return builder
            .AddResource(DocumentDBContainer)
            .WithEndpoint(port: port, targetPort: DefaultContainerPort, name: DocumentDBServerResource.PrimaryEndpointName)
            .WithImage(DocumentDBContainerImageTags.Image, DocumentDBContainerImageTags.Tag)
            .WithImageRegistry(DocumentDBContainerImageTags.Registry)
            .WithAnnotation(defaultPullPolicy, ResourceAnnotationMutationBehavior.Replace)
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables[UserEnvVarName] = DocumentDBContainer.UserNameReference;
                context.EnvironmentVariables[PasswordEnvVarName] = DocumentDBContainer.PasswordParameter!;
            })
            .WithHealthCheck(healthCheckKey)
            .SubscribeMinimumPgVariantImageGuard()
            .SubscribeDataStorageGuard();
    }

    /// <summary>
    /// Subscribes a <see cref="BeforeResourceStartedEvent"/> handler that throws
    /// <see cref="InvalidOperationException"/> when the resource's effective image tag names a
    /// PostgreSQL backend variant upstream does not publish for that DocumentDB version — see
    /// <see cref="DocumentDBContainerImageTags.MinimumVersionByPgVariant"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Subscribed from <c>AddDocumentDB</c> rather than from <see cref="WithPostgresVersion"/>,
    /// because neither half of the tag is a problem on its own and the documented precedence is
    /// "last call wins": selecting <c>Pg18</c> before <c>V0_114_0</c> is perfectly legitimate,
    /// so only the effective tag at start time can be judged.
    /// </para>
    /// <para>
    /// Same carve-outs as <see cref="SubscribeMinimumPostgresImageGuard"/>: custom images, tags
    /// outside the strict <c>pg{NN}-X.Y.Z</c> grammar and caller-owned Dockerfile builds are
    /// exempt. Unlike that guard this one is always subscribed, so the exempt paths stay silent
    /// rather than warning on every app that pins a custom image.
    /// </para>
    /// <para>
    /// The subscription reports the failure while the resource is being started, which is where a
    /// caller sees it; it is not what makes the floor hold. A subscriber registered after this
    /// package runs afterwards and can replace the image it cleared, so the same rule — stated
    /// once in <see cref="DescribeUnpublishedPostgresVariant"/> — is applied again at the
    /// checkpoints Aspire never caches. See <see cref="DescribeIncompatibleImage"/>.
    /// </para>
    /// </remarks>
    private static IResourceBuilder<DocumentDBServerResource> SubscribeMinimumPgVariantImageGuard(
        this IResourceBuilder<DocumentDBServerResource> builder)
    {
        builder.ApplicationBuilder.Eventing.Subscribe<BeforeResourceStartedEvent>(
            builder.Resource,
            (evt, ct) =>
            {
                // The image the orchestrator prepared, not the annotation as it now reads.
                VerifyImageSeal(evt.Resource);

                if (DescribeUnpublishedPostgresVariant(evt.Resource, ResolveEffectiveImage(evt.Resource)) is { } incompatible)
                {
                    throw incompatible;
                }

                return Task.CompletedTask;
            });

        return builder;
    }

    /// <summary>
    /// The unpublished-variant floor, stated once and evaluated against one effective image.
    /// </summary>
    /// <remarks>
    /// Only a curated image is pulled by tag from the upstream registry. A fork publishing its own
    /// images decides its own variant matrix, a resource built from the caller's own Dockerfile
    /// never resolves that tag at all, and a digest pin resolves something the tag does not name —
    /// so the floor applies to exactly the origin that carries a known version.
    /// </remarks>
    /// <returns>
    /// The failure to raise, or <see langword="null"/> when the image satisfies the floor or its
    /// version is not known.
    /// </returns>
    private static InvalidOperationException? DescribeUnpublishedPostgresVariant(
        IResource resource,
        DocumentDBEffectiveImage image)
    {
        if (image is not { Origin: DocumentDBImageOrigin.Curated, KnownVersion: { } docVersion })
        {
            return null;
        }

        if (!DocumentDBContainerImageTags.MinimumVersionByPgVariant.TryGetValue(image.PostgresVariant, out var minimum) ||
            docVersion >= minimum)
        {
            return null;
        }

        return new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' resolves to image tag " +
            $"'{image.Tag}', but upstream only publishes pg{image.PostgresVariant} images " +
            $"from DocumentDB v{minimum} onwards. That tag does not exist on " +
            $"{DocumentDBContainerImageTags.Registry}/{DocumentDBContainerImageTags.Image}, " +
            $"so starting the resource would fail with an opaque manifest-not-found error. " +
            $"Recovery: pair " +
            $"'.WithPostgresVersion(DocumentDBPostgresVersion.Pg{image.PostgresVariant})' " +
            $"with DocumentDB v{minimum} or newer, or choose a PostgreSQL variant that " +
            $"exists for v{docVersion}.");
    }

    /// <summary>
    /// The <see cref="WithPostgresEndpoint"/> credential floor, stated once and evaluated against
    /// one effective image.
    /// </summary>
    /// <remarks>
    /// Whether the floor applies is read from the model rather than remembered at
    /// <see cref="WithPostgresEndpoint"/> time, so a checkpoint that judges the final image judges
    /// the final endpoint set with it. The carve-outs are the same ones
    /// <see cref="DescribeUnpublishedPostgresVariant"/> gets from the origin; the early guard warns
    /// about them, and this states only the failure.
    /// </remarks>
    private static InvalidOperationException? DescribePostgresEndpointFloor(
        IResource resource,
        DocumentDBEffectiveImage image)
    {
        if (image is not { Origin: DocumentDBImageOrigin.Curated, KnownVersion: { } docVersion } ||
            docVersion >= DocumentDBContainerImageTags.MinimumPostgresEndpointVersion ||
            !PublishesPostgresEndpoint(resource))
        {
            return null;
        }

        return new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' is configured with image tag " +
            $"'{image.Tag}', but WithPostgresEndpoint() requires DocumentDB " +
            $"v{DocumentDBContainerImageTags.MinimumPostgresEndpointVersion} or later. " +
            $"Earlier images hard-code the PostgreSQL admin credentials to " +
            $"'docdb_admin'/'Admin100', so the Aspire-generated postgresql:// connection " +
            $"string would silently fail to authenticate. Recovery: chain " +
            $"'.WithImageTag(\"pg{{NN}}-{DocumentDBContainerImageTags.MinimumPostgresEndpointVersion}\")' " +
            $"(or newer) after AddDocumentDB(...). See " +
            $"https://github.com/microsoft/azure-databases-aspire/issues/71.");
    }

    /// <summary>
    /// Every hard image-compatibility floor this package enforces, evaluated together against the
    /// image the resource will actually run as the model now stands.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The floors are also subscribed as <see cref="BeforeResourceStartedEvent"/> handlers, which
    /// is what reports them while the resource is still being started rather than at the moment
    /// the container is created. That is not on its own sufficient: a subscriber registered after
    /// this package runs after those handlers, so an image they cleared can still be replaced
    /// before anything reads it. This is therefore called from the checkpoints Aspire never
    /// caches, where the image being judged is the last word on the subject.
    /// </para>
    /// <para>
    /// The variant floor is judged first, matching the order the two subscriptions are registered
    /// in, so a tag that breaks both rules reports the same failure it always has.
    /// </para>
    /// </remarks>
    private static InvalidOperationException? DescribeIncompatibleImage(IResource resource)
    {
        var image = ResolveEffectiveImage(resource);

        return DescribeUnpublishedPostgresVariant(resource, image)
            ?? DescribePostgresEndpointFloor(resource, image);
    }

    /// <summary>
    /// Whether the resource publishes the PostgreSQL coordinator endpoint, which is what makes the
    /// credential floor apply to it.
    /// </summary>
    private static bool PublishesPostgresEndpoint(IResource resource) =>
        resource.Annotations.OfType<EndpointAnnotation>()
            .Any(endpoint => endpoint.Name == DocumentDBServerResource.PostgresEndpointName);

    /// <summary>
    /// How much this package can know about the container image a DocumentDB resource will
    /// actually run.
    /// </summary>
    private enum DocumentDBImageOrigin
    {
        /// <summary>The resource carries no <see cref="ContainerImageAnnotation"/> at all.</summary>
        None,

        /// <summary>
        /// The image is the output of a container build the caller owns, so nothing this package
        /// documents about a published DocumentDB release has been established for it.
        /// </summary>
        DockerfileBuild,

        /// <summary>A repository other than the curated <c>documentdb-local</c> one.</summary>
        CustomRepository,

        /// <summary>
        /// The curated repository, with a tag outside the strict <c>pg{NN}-X.Y.Z</c> grammar.
        /// </summary>
        UnrecognizedTag,

        /// <summary>
        /// The curated repository, pinned by digest. The digest is what the runtime resolves, so
        /// the version is unknown whatever tag the reference also carries.
        /// </summary>
        DigestPinned,

        /// <summary>
        /// The curated repository with a tag this build recognises — the only origin that carries
        /// a DocumentDB version.
        /// </summary>
        Curated,
    }

    /// <summary>
    /// What this package knows about the container image a DocumentDB resource will run.
    /// </summary>
    /// <remarks>
    /// <see cref="KnownVersion"/> and <see cref="PostgresVariant"/> are populated only when
    /// <see cref="Origin"/> is <see cref="DocumentDBImageOrigin.Curated"/>, which in particular
    /// means never when a <see cref="Digest"/> is present. Every version-dependent decision in
    /// this package is therefore gated on <c>KnownVersion is { } version</c>: one place decides
    /// what is known, and no caller can conclude a version from an image whose version is not
    /// known.
    /// </remarks>
    /// <param name="Origin">How much is known about the image.</param>
    /// <param name="Image">
    /// The repository as the annotation spells it, for diagnostics. It is not the identity: see
    /// <see cref="DocumentDBContainerImageTags.NamesCuratedRepository"/>.
    /// </param>
    /// <param name="Tag">The effective tag, whether the annotation or the reference carried it.</param>
    /// <param name="Digest">
    /// The effective digest, whether the annotation or the reference carried it, without its
    /// algorithm prefix.
    /// </param>
    /// <param name="PostgresVariant">The PostgreSQL major version of a curated tag.</param>
    /// <param name="KnownVersion">The DocumentDB version of a curated tag.</param>
    private readonly record struct DocumentDBEffectiveImage(
        DocumentDBImageOrigin Origin,
        string? Image,
        string? Tag,
        string? Digest,
        int PostgresVariant,
        Version? KnownVersion);

    /// <summary>
    /// Resolves what this package knows about the container image <paramref name="resource"/>
    /// will actually run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A container build the caller owns is decided first and unconditionally, because for such a
    /// resource the image annotation does not describe what runs. Aspire keeps the
    /// <see cref="ContainerImageAnnotation"/> that <c>AddDocumentDB</c> installs when
    /// <c>WithDockerfile(...)</c> is chained onto the resource, and a caller may also point that
    /// annotation at the official repository and tag afterwards, so a Dockerfile-built resource
    /// can be annotated indistinguishably from an official release while running an image built
    /// from an arbitrary <c>Dockerfile</c> — one that merely inherits the official image as its
    /// base, or does not use it at all. What runs is the build output: the manifest emits
    /// <c>build</c> instead of <c>image</c>, and in run mode the orchestrator builds the context
    /// before starting the container. None of the release properties this package acts on — the
    /// <c>/data</c> volume declaration, the data-directory <c>flock</c>, the PostgreSQL credential
    /// pass-through, the gateway configuration layout and entrypoint — has been proven for such an
    /// image, so it is classified as unknown rather than granted them on the strength of a label.
    /// </para>
    /// <para>
    /// <see cref="DockerfileBuildAnnotation"/> is the single authoritative signal, and one check
    /// covers every entry point: <c>WithDockerfile</c>, <c>WithDockerfileFactory</c> and
    /// <c>WithDockerfileBuilder</c> all add it — the last adds a
    /// <c>DockerfileBuilderCallbackAnnotation</c> beside it, not instead of it.
    /// <c>DockerfileBaseImageAnnotation</c> on its own is not a build: it selects base images for
    /// a <em>generated</em> Dockerfile, and with no build to generate one it changes neither the
    /// image a container resource pulls nor the manifest it publishes.
    /// </para>
    /// <para>
    /// Everything else is decided on the reference Aspire composes rather than on
    /// <see cref="ContainerImageAnnotation.Image"/> alone, because the boundary between registry
    /// and repository is the caller's to move: see
    /// <see cref="DocumentDBContainerImageTags.NamesCuratedRepository"/>. A tag or digest the
    /// annotation supplies wins over one written into the reference, and two tags in one reference
    /// are contradictory — Aspire emits <c>repo:a:b</c>, which resolves to nothing — so neither is
    /// trusted.
    /// </para>
    /// <para>
    /// A digest beats every tag. A reference may carry both — <c>repo:pg17-0.116.0@sha256:...</c>,
    /// or an inline tag beside an annotation <c>SHA256</c>, or the reverse — and the runtime
    /// resolves the digest and ignores the tag, so the tag names whichever release the caller
    /// last typed rather than the image that starts. Reading a version out of it would let an
    /// image predating the <c>/data</c> volume, the data-directory <c>flock</c> or a credential
    /// floor inherit the promises of a release it is not. So any digest at all classifies the
    /// resource as <see cref="DocumentDBImageOrigin.DigestPinned"/>, which carries no version;
    /// the repository is still known, which is what lets the telemetry API reject the pin with a
    /// message instead of silently skipping it.
    /// </para>
    /// </remarks>
    private static DocumentDBEffectiveImage ResolveModelImage(IResource resource)
    {
        var image = resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault();

        if (resource.Annotations.OfType<DockerfileBuildAnnotation>().Any())
        {
            return new(DocumentDBImageOrigin.DockerfileBuild, image?.Image, image?.Tag, image?.SHA256, 0, null);
        }

        if (image is null)
        {
            return new(DocumentDBImageOrigin.None, null, null, null, 0, null);
        }

        var curated = DocumentDBContainerImageTags.NamesCuratedRepository(
            image.Registry, image.Image, out var inlineTag, out var inlineDigest);

        var tag = string.IsNullOrEmpty(image.Tag) ? inlineTag : image.Tag;
        var digest = string.IsNullOrEmpty(image.SHA256) ? inlineDigest : image.SHA256;

        // Two tags in one reference contradict each other. A digest given twice needs no such
        // rule: any digest at all already forces the version unknown.
        var ambiguousTag = !string.IsNullOrEmpty(image.Tag) && inlineTag is not null;

        if (!curated)
        {
            return new(DocumentDBImageOrigin.CustomRepository, image.Image, tag, digest, 0, null);
        }

        if (!string.IsNullOrEmpty(digest))
        {
            return new(DocumentDBImageOrigin.DigestPinned, image.Image, tag, digest, 0, null);
        }

        if (ambiguousTag ||
            !DocumentDBContainerImageTags.TryParseDocumentDBTag(tag, out var pg, out var version))
        {
            return new(DocumentDBImageOrigin.UnrecognizedTag, image.Image, tag, digest, 0, null);
        }

        return new(DocumentDBImageOrigin.Curated, image.Image, tag, digest, pg, version);
    }

    /// <summary>
    /// What this package knows about the image the resource will really run: the seal a run takes
    /// before the orchestrator prepares anything, and the live model when there is none.
    /// </summary>
    /// <remarks>
    /// Every version-dependent decision in this package goes through here, so all of them judge
    /// one image — the one the container runtime is committed to. See
    /// <see cref="DocumentDBImageSealLifecycleHook"/> for why the model on its own is not that
    /// image, and <see cref="ResolveModelImage"/> for the live reading, which only the seal itself
    /// and the check that the model still agrees with it are allowed to use. Outside a run no seal
    /// is ever taken and this is exactly <see cref="ResolveModelImage"/> — a publish reads the
    /// model at serialization time, which is the only image a publish has.
    /// </remarks>
    private static DocumentDBEffectiveImage ResolveEffectiveImage(IResource resource) =>
        resource.Annotations.OfType<DocumentDBImageSealAnnotation>().LastOrDefault() is { } seal
            ? seal.Image
            : ResolveModelImage(resource);

    /// <summary>
    /// The image and build origin a run has been committed to, recorded at the last phase before
    /// the orchestrator reads them.
    /// </summary>
    private sealed class DocumentDBImageSealAnnotation(
        DocumentDBEffectiveImage image,
        string? reference,
        System.Collections.Immutable.ImmutableArray<DockerfileBuildAnnotation> build) : IResourceAnnotation
    {
        /// <summary>What this package knows about the sealed image.</summary>
        public DocumentDBEffectiveImage Image { get; } = image;

        /// <summary>
        /// The image reference exactly as Aspire composes it for the container spec —
        /// <see cref="ResourceExtensions.TryGetContainerImageName(IResource, out string?)"/> — so
        /// the seal is literally the string the orchestrator snapshots rather than a
        /// re-derivation of it. That includes the <c>registry/</c> prefix, the <c>@sha256:</c>
        /// form a digest pin takes, and the built-image name a Dockerfile origin substitutes.
        /// </summary>
        public string? Reference { get; } = reference;

        /// <summary>
        /// The build definitions the resource carried, by identity and in order. They decide both
        /// what <see cref="Reference"/> resolves to and whether the image is a published release
        /// at all, and a replacement can leave the reference untouched.
        /// </summary>
        public System.Collections.Immutable.ImmutableArray<DockerfileBuildAnnotation> Build { get; } = build;
    }

    /// <summary>
    /// Marks a resource's manifest checkpoint so that one prerequisite can put every DocumentDB
    /// checkpoint — a server's and a database's alike — back in the position the publisher reads,
    /// without knowing what kind of resource carries it.
    /// </summary>
    /// <remarks>
    /// The checkpoints are installed while the model is built and are moved back to last at each
    /// lifecycle event, but an event is not the last word: a <see cref="BeforeStartEvent"/> or
    /// <see cref="Publishing.BeforePublishEvent"/> subscriber registered after this package runs
    /// after this package's own, and one that calls <c>WithManifestPublishingCallback(...)</c>
    /// displaces the checkpoint for good — the publisher reads the last annotation and no other,
    /// so the checkpoint simply never runs and the entry is written unjudged. Recording the
    /// checkpoint on the resource is what lets <see cref="RestoreManifestCheckpoints"/> find every
    /// one of them at a phase no subscriber can be registered after.
    /// </remarks>
    private sealed class DocumentDBManifestCheckpointAnnotation(ManifestPublishingCallbackAnnotation checkpoint)
        : IResourceAnnotation
    {
        public ManifestPublishingCallbackAnnotation Checkpoint { get; } = checkpoint;
    }

    /// <summary>
    /// Puts every DocumentDB manifest checkpoint in the model back in the position the publisher
    /// reads.
    /// </summary>
    /// <remarks>
    /// Servers and databases together, because both publish something this package is answerable
    /// for and both can be displaced the same way. Exclusion and a caller's own writer are
    /// preserved: <see cref="EstablishManifestCheckpoint"/> leaves a callback-less annotation —
    /// Aspire's <c>ExcludeFromManifest()</c> — in place and takes the checkpoint out, and the
    /// checkpoint hands the writing on to whatever it displaced.
    /// </remarks>
    private static void RestoreManifestCheckpoints(DistributedApplicationModel model)
    {
        foreach (var resource in model.Resources)
        {
            // Snapshot first: establishing a checkpoint adds to and removes from the same
            // annotation collection this is reading.
            foreach (var marked in resource.Annotations.OfType<DocumentDBManifestCheckpointAnnotation>().ToArray())
            {
                EstablishManifestCheckpoint(resource, marked.Checkpoint);
            }
        }
    }

    /// <summary>
    /// Registers the one prerequisite that runs after every event subscriber and before the
    /// publisher serializes anything: a pipeline configuration callback that puts every DocumentDB
    /// manifest checkpoint back in the position the publisher reads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The events are not enough on their own. Aspire publishes
    /// <see cref="Publishing.BeforePublishEvent"/> and only then executes the publishing pipeline,
    /// and a subscriber registered after this package's — from an app host, or from a lifecycle
    /// hook, both of which are ordinary — runs after this package has taken the last position
    /// back. If that subscriber calls <c>WithManifestPublishingCallback(...)</c> on a resource, its
    /// annotation is appended behind the checkpoint, the publisher reads the last annotation and no
    /// other, and the checkpoint never runs at all: the entry is written from a callback that can
    /// change the parent's TLS settings halfway through, with nothing left to notice.
    /// </para>
    /// <para>
    /// A pipeline configuration callback closes that window. Aspire resolves the pipeline's steps
    /// once, inside the publishing pipeline and before the first step runs — the manifest is
    /// written by a step — and configuration callbacks are the first thing that resolution does.
    /// That is strictly after <see cref="Publishing.BeforePublishEvent"/> has been published to
    /// every subscriber and strictly before anything is serialized, which is the whole of what the
    /// checkpoints need. The callback is registered once per application, from the hook that
    /// already runs once per application, and it is idempotent: it only moves annotations that are
    /// already there.
    /// </para>
    /// <para>
    /// The per-event retakes are kept as well. They are what keeps the checkpoints in place for the
    /// resource-level rules that read them earlier, and this prerequisite is the last word rather
    /// than a replacement for them.
    /// </para>
    /// </remarks>
    private static void RegisterManifestCheckpointPrerequisite(IServiceProvider services, DistributedApplicationModel model)
    {
#pragma warning disable ASPIREPIPELINES001 // The publishing pipeline is the only phase after every event subscriber and before serialization.
        if (services.GetService<Pipelines.IDistributedApplicationPipeline>() is not { } pipeline)
        {
            return;
        }

        pipeline.AddPipelineConfiguration(_ =>
        {
            RestoreManifestCheckpoints(model);
            return Task.CompletedTask;
        });
#pragma warning restore ASPIREPIPELINES001
    }

    /// <summary>
    /// Seals the image every DocumentDB resource in the model will run, at the last phase that is
    /// guaranteed to precede the orchestrator's own reading of it, and registers the prerequisite
    /// that puts the manifest checkpoints back after the last subscriber can have displaced them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Aspire snapshots a container's image into the DCP container spec while it prepares
    /// resources — <c>ContainerCreator.PrepareObjects()</c> calls
    /// <see cref="ResourceExtensions.TryGetContainerImageName(IResource, out string?)"/> once and
    /// creates the spec from the result — and nothing re-reads
    /// <see cref="ContainerImageAnnotation"/> for it afterwards. That preparation happens before
    /// endpoints are allocated, so <see cref="ResourceEndpointsAllocatedEvent"/>,
    /// <see cref="BeforeResourceStartedEvent"/> and the container-runtime-argument callbacks all
    /// run after the image is already fixed. A check that read the annotation at any of those
    /// phases would be judging a different image from the one being started: raising the tag from
    /// a subscriber makes a floor pass while the old image starts, and lowering it makes this
    /// package promise a data-directory interlock the running release does not have.
    /// </para>
    /// <para>
    /// <see cref="IDistributedApplicationLifecycleHook.BeforeStartAsync"/> is the answer rather
    /// than <see cref="BeforeStartEvent"/>: Aspire publishes that event, then runs every lifecycle
    /// hook, then the before-start pipeline, and only then starts the host and the orchestrator. A
    /// hook therefore runs after every <see cref="BeforeStartEvent"/> subscriber — including ones
    /// registered after <c>AddDocumentDB</c>, which is exactly where ordinary late configuration
    /// lives — and still strictly before anything is prepared. Configuration written before that
    /// point is ordinary and is sealed as it stands; a change made after it is refused by
    /// <see cref="VerifyImageSeal"/>.
    /// </para>
    /// <para>
    /// One hook seals the whole model, not one hook per resource: it is registered with
    /// <c>TryAddLifecycleHook</c>, which deduplicates on service and implementation type, and it
    /// walks the model rather than closing over a resource.
    /// </para>
    /// <para>
    /// Run mode only. A publish never prepares a container: the manifest is written from the model
    /// at serialization time, which is later than every lifecycle phase, so there the model is the
    /// authority and sealing it would report ordinary publish-time configuration as a change. What
    /// protects a publish is the manifest checkpoint, which judges the resource while it is being
    /// serialized.
    /// </para>
    /// </remarks>
#pragma warning disable CS0618 // The lifecycle-hook phase has no eventing equivalent that runs after every BeforeStartEvent subscriber.
    private sealed class DocumentDBImageSealLifecycleHook(
        DistributedApplicationExecutionContext executionContext,
        IServiceProvider services)
        : IDistributedApplicationLifecycleHook
    {
        public Task BeforeStartAsync(DistributedApplicationModel appModel, CancellationToken cancellationToken = default)
        {
            RegisterManifestCheckpointPrerequisite(services, appModel);

            foreach (var resource in appModel.Resources.OfType<DocumentDBServerResource>())
            {
                // Publish too: a deployment target may read the pull policy from the model.
                DropDefaultPullPolicyForCallerImage(resource);

                if (executionContext.IsRunMode)
                {
                    SealLaunchImage(resource);
                }
            }

            return Task.CompletedTask;
        }
    }
#pragma warning restore CS0618

    // A caller's own build or repository may exist only locally, where Always would fail the start.
    private static void DropDefaultPullPolicyForCallerImage(DocumentDBServerResource resource)
    {
        if (resource.DefaultImagePullPolicy is { } defaultPullPolicy &&
            ResolveModelImage(resource).Origin is DocumentDBImageOrigin.DockerfileBuild or DocumentDBImageOrigin.CustomRepository)
        {
            resource.Annotations.Remove(defaultPullPolicy);
        }
    }

    private static void SealLaunchImage(DocumentDBServerResource resource)
    {
        if (resource.Annotations.OfType<DocumentDBImageSealAnnotation>().Any())
        {
            return;
        }

        resource.Annotations.Add(new DocumentDBImageSealAnnotation(
            ResolveModelImage(resource),
            resource.TryGetContainerImageName(out var reference) ? reference : null,
            [.. resource.Annotations.OfType<DockerfileBuildAnnotation>()]));
    }

    /// <summary>
    /// Fails the resource when its image or build origin no longer matches the one the run was
    /// sealed on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called from the checkpoints that run after the seal and cannot be cached: the
    /// container-runtime-arguments callback, which Aspire re-invokes on every container creation,
    /// and the per-resource start event, which is where a caller sees the failure reported against
    /// the resource. Nothing is repaired: the spec the orchestrator holds was built from the sealed
    /// reference and cannot be rewritten from here, so the only honest outcome is to refuse to
    /// start rather than to run one image while every rule in this package judged another.
    /// </para>
    /// <para>
    /// Image references are configuration, not credentials, so both are named: knowing which two
    /// images disagree is the whole content of the diagnostic.
    /// </para>
    /// <para>
    /// Outside a run there is no seal and this does nothing.
    /// </para>
    /// </remarks>
    private static void VerifyImageSeal(IResource resource)
    {
        if (resource.Annotations.OfType<DocumentDBImageSealAnnotation>().LastOrDefault() is not { } seal)
        {
            return;
        }

        var reference = resource.TryGetContainerImageName(out var current) ? current : null;

        var change =
            !string.Equals(reference, seal.Reference, StringComparison.Ordinal)
                ? "the image reference it will run changed"
            : !SameBuildOrigin(resource, seal)
                ? "the container build it is produced by was added, removed or replaced"
            : !ResolveModelImage(resource).Equals(seal.Image)
                ? "the release the image names changed"
            : null;

        if (change is null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' changed the container image it will run after " +
            $"this package sealed it: {change}. Aspire snapshots a container's image into the DCP " +
            $"container spec while it prepares resources, which is before endpoints are allocated " +
            $"and before the resource-start event is published, so a change made after the image " +
            $"it will run had already been settled lands in the application model but never " +
            $"reaches the container runtime: the container would run the sealed reference while " +
            $"this package judged the current one — its version floors, its data-directory " +
            $"interlock and its declared-volume advice would all describe an image that is not the " +
            $"one starting. The resource is failed instead. " +
            $"Sealed reference: '{DescribeReference(seal.Reference)}'. " +
            $"Current reference: '{DescribeReference(reference)}'. " +
            $"Recovery: choose the image while the application model is being built — " +
            $"WithImage(...), WithImageTag(...), WithImageRegistry(...), WithImageSHA256(...), " +
            $"WithDockerfile(...) — or at the latest from a BeforeStartEvent subscriber, rather " +
            $"than from a ResourceEndpointsAllocatedEvent or BeforeResourceStartedEvent subscriber " +
            $"or an IDistributedApplicationLifecycleHook that runs after this package's.");

        static string DescribeReference(string? reference) => reference ?? "<none>";
    }

    /// <summary>
    /// Compares the build definitions by identity, in order. Identity rather than value, because a
    /// replacement can be indistinguishable by value and still carry a different Dockerfile
    /// factory; order, because Aspire builds from the single build annotation a resource carries
    /// and refuses the resource outright when there is more than one, so no legitimate reordering
    /// exists.
    /// </summary>
    private static bool SameBuildOrigin(IResource resource, DocumentDBImageSealAnnotation seal)
    {
        var current = resource.Annotations.OfType<DockerfileBuildAnnotation>().ToArray();

        if (current.Length != seal.Build.Length)
        {
            return false;
        }

        for (var index = 0; index < current.Length; index++)
        {
            if (!ReferenceEquals(current[index], seal.Build[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Adds a DocumentDB database to the application model.
    /// </summary>
    /// <remarks>
    /// The database resource inherits the parent server's connection string and appends the database name.
    /// Services should reference the database resource (not the server) via <c>.WithReference(db)</c>.
    /// This resource includes a built-in health check. When this resource is referenced as a dependency
    /// using the <see cref="ResourceBuilderExtensions.WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/>
    /// extension method then the dependent resource will wait until the DocumentDB database responds to ping.
    /// </remarks>
    /// <param name="builder">The DocumentDB server resource builder.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <param name="databaseName">The name of the database. If not provided, this defaults to the same value as <paramref name="name"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <example>
    /// <code>
    /// var server = builder.AddDocumentDB("documentdb");
    /// var ordersDb = server.AddDatabase("orders");
    /// var usersDb = server.AddDatabase("users");
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBDatabaseResource> AddDatabase(this IResourceBuilder<DocumentDBServerResource> builder, [ResourceName] string name, string? databaseName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        // Use the resource name as the database name if it's not provided
        databaseName ??= name;

        var DocumentDBDatabase = new DocumentDBDatabaseResource(name, databaseName, builder.Resource);
        builder.Resource.AddDatabase(DocumentDBDatabase);

        string? connectionString = null;

        builder.ApplicationBuilder.Eventing.Subscribe<ConnectionStringAvailableEvent>(DocumentDBDatabase, async (@event, ct) =>
        {
            connectionString = await DocumentDBDatabase.ConnectionStringExpression.GetValueAsync(ct).ConfigureAwait(false)
                ?? throw new DistributedApplicationException($"ConnectionStringAvailableEvent was published for the '{DocumentDBDatabase.Name}' resource but the connection string was null.");
        });

        var healthCheckKey = $"{name}_check";
        // cache the database instance so it is reused on subsequent calls to the health check
        IMongoDatabase? database = null;
        builder.ApplicationBuilder.Services.AddHealthChecks()
            .AddMongoDb(
                _ => database ??=
                    new MongoClient(connectionString ?? throw new InvalidOperationException("Connection string is unavailable"))
                        .GetDatabase(databaseName),
                name: healthCheckKey);

        return builder.ApplicationBuilder
            .AddResource(DocumentDBDatabase)
            .WithHealthCheck(healthCheckKey)
            .InstallDatabaseManifestCheckpoint();
    }

    /// <summary>
    /// Installs the checkpoint that judges a database's published connection string while the
    /// database is being serialized.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A database's manifest entry is a connection string and nothing else, and that string is
    /// built from the parent server's TLS settings —
    /// <see cref="DocumentDBServerResource.BuildConnectionString"/> — so the same mutation the
    /// server's checkpoint exists to catch changes what every child publishes too. The two are
    /// written as separate entries, and writing either of them can run a callback that changes the
    /// other: Aspire pulls a resource referenced by a connection string into the manifest while
    /// writing the entry that references it, and the server's own entry evaluates its environment
    /// callbacks. So the child is checked where the child is written rather than only where the
    /// parent is.
    /// </para>
    /// <para>
    /// The checkpoint holds the position the publisher reads — last — and hands the writing on to
    /// whatever it displaced, so the entry is byte-for-byte the one Aspire would have produced: a
    /// caller's own <c>WithManifestPublishingCallback(...)</c> still writes it, and
    /// <c>ExcludeFromManifest()</c> still excludes it, because a resource that emits nothing
    /// publishes no connection string to judge.
    /// </para>
    /// </remarks>
    private static IResourceBuilder<DocumentDBDatabaseResource> InstallDatabaseManifestCheckpoint(
        this IResourceBuilder<DocumentDBDatabaseResource> builder)
    {
        var resource = builder.Resource;
        ManifestPublishingCallbackAnnotation? checkpoint = null;

        checkpoint = new ManifestPublishingCallbackAnnotation(async context =>
        {
            var security = CaptureConnectionStringSecurity(resource.Parent, resource);

            var displaced = resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>()
                .LastOrDefault(annotation => !ReferenceEquals(annotation, checkpoint));

            if (displaced is null)
            {
                // What Aspire writes for an IResourceWithConnectionString that is not a container,
                // an executable, a project or a parameter.
                context.Writer.WriteString("type", "value.v0");
                context.WriteConnectionString(resource);
            }
            else if (displaced.Callback is { } callback)
            {
                await callback(context).ConfigureAwait(false);
            }

            VerifyDatabaseConnectionStringUnchanged(resource, security);
        });

        resource.Annotations.Add(checkpoint);
        resource.Annotations.Add(new DocumentDBManifestCheckpointAnnotation(checkpoint));

        // ExcludeFromManifest() and WithManifestPublishingCallback() both append after this, and
        // the publisher reads only the last annotation, so the position is taken back at the two
        // phases a publish raises before it serializes anything — and, after every subscriber those
        // phases can reach, by the publishing-pipeline prerequisite that
        // RegisterManifestCheckpointPrerequisite installs.
        builder.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            EstablishManifestCheckpoint(resource, checkpoint);
            return Task.CompletedTask;
        });

        builder.ApplicationBuilder.Eventing.Subscribe<Publishing.BeforePublishEvent>((_, _) =>
        {
            EstablishManifestCheckpoint(resource, checkpoint);
            return Task.CompletedTask;
        });

        return builder;
    }

    /// <summary>
    /// Fails the publish when a database's published connection string, or the TLS state behind it,
    /// changed while its entry was being written.
    /// </summary>
    /// <remarks>
    /// Nothing is repaired: the string is already in the writer and cannot be taken back. No value
    /// is reported either — the connection string carries the resource's credentials, and the name
    /// of what changed is the whole of what is safe and the whole of what is useful.
    /// </remarks>
    private static void VerifyDatabaseConnectionStringUnchanged(
        DocumentDBDatabaseResource resource,
        ConnectionStringSecuritySnapshot before)
    {
        var after = CaptureConnectionStringSecurity(resource.Parent, resource);

        var change =
            after.Tls != before.Tls
                ? "whether it uses TLS changed"
            : after.AllowInsecureTls != before.AllowInsecureTls
                ? "whether it accepts an invalid TLS certificate changed"
            : !string.Equals(after.Expression, before.Expression, StringComparison.Ordinal)
                ? "the connection string itself changed"
            : null;

        if (change is null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"DocumentDB database resource '{resource.Name}' was changed while its manifest entry " +
            $"was being written: {change}. A database publishes nothing but the connection string " +
            $"its parent server '{resource.Parent.Name}' builds, and Aspire writes that string " +
            $"before it evaluates any environment callback, so a change made from inside one lands " +
            $"in the model but not in the entry — the published string would secure the connection " +
            $"the way it was before the change, and every deployment reading the manifest would " +
            $"follow it. The publish is failed and the partly written manifest is abandoned rather " +
            $"than completed. Recovery: call UseTls(...)/AllowInsecureTls(...) on the server while " +
            $"the application model is being built, not from a WithEnvironment(...) callback.");
    }

    /// <summary>
    /// Configures the host port that the DocumentDB resource is exposed on instead of using randomly assigned port.
    /// </summary>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="port">The port to bind on the host. If <see langword="null"/> is used random port will be assigned.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <example>
    /// <code>
    /// var server = builder.AddDocumentDB("documentdb")
    ///                     .WithHostPort(10260);
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> WithHostPort(this IResourceBuilder<DocumentDBServerResource> builder, int? port)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithEndpoint(DocumentDBServerResource.PrimaryEndpointName, endpoint =>
        {
            endpoint.Port = port;
        });
    }

    /// <summary>
    /// Exposes the PostgreSQL backend coordinator port of the DocumentDB Local container
    /// (default container port <c>9712</c>) as a second endpoint on the resource.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <c>documentdb-local</c> container bundles a MongoDB-compatible gateway and a
    /// PostgreSQL coordinator listening on separate ports. By default this integration only
    /// publishes the gateway port (<c>10260</c>) and surfaces a <c>mongodb://</c> connection
    /// string. Calling <see cref="WithPostgresEndpoint"/> additionally publishes the
    /// PostgreSQL port so consumers can use psql/Npgsql/etc. directly, and enables
    /// <see cref="DocumentDBServerResource.PostgresConnectionStringExpression"/>.
    /// </para>
    /// <para>
    /// The endpoint uses the same <c>userName</c>/<c>password</c> parameters as the gateway
    /// because the container provisions a single admin user shared by both surfaces.
    /// The default database in the resulting URI is <c>postgres</c>, matching the upstream
    /// entrypoint, which connects with <c>-d postgres</c>.
    /// </para>
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="port">
    /// The host port to bind to. If <see langword="null"/> a random port is assigned.
    /// </param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <example>
    /// <code>
    /// var documentDB = builder.AddDocumentDB("documentdb")
    ///                         .WithPostgresEndpoint();
    ///
    /// builder.AddProject&lt;Projects.Worker&gt;("worker")
    ///        .WithEnvironment("ConnectionStrings__pg", documentDB.Resource.PostgresConnectionStringExpression);
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> WithPostgresEndpoint(
        this IResourceBuilder<DocumentDBServerResource> builder,
        int? port = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Resource.Annotations.OfType<EndpointAnnotation>()
                .Any(e => e.Name == DocumentDBServerResource.PostgresEndpointName))
        {
            throw new InvalidOperationException(
                $"A PostgreSQL endpoint has already been added to resource '{builder.Resource.Name}'. " +
                $"Call '{nameof(WithPostgresEndpoint)}()' at most once per DocumentDB resource.");
        }

        return builder
            .WithEndpoint(
                port: port,
                targetPort: DefaultPostgresContainerPort,
                scheme: "postgresql",
                name: DocumentDBServerResource.PostgresEndpointName)
            .WithDocumentDBEnvironment(context =>
            {
                // Explicitly opt the upstream entrypoint into accepting external PostgreSQL
                // connections (sets PGOPTIONS=-e -> listen_addresses='*' + permissive pg_hba.conf).
                // Setting this is required so publishing the host port produces a reachable
                // server even on upstream container builds where the entrypoint's default
                // ALLOW_EXTERNAL_CONNECTIONS handling is corrected.
                context.EnvironmentVariables[AllowExternalConnectionsEnvVarName] = "true";
            })
            .SubscribeMinimumPostgresImageGuard();
    }

    /// <summary>
    /// Subscribes a <see cref="BeforeResourceStartedEvent"/> handler that throws
    /// <see cref="InvalidOperationException"/> if the resource's effective container image
    /// tag is older than <see cref="DocumentDBContainerImageTags.MinimumPostgresEndpointVersion"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler is registered AFTER endpoint and environment configuration have run,
    /// but executes at run-time via the orchestrator, which honours the documented
    /// "last call wins" precedence: a <c>WithImageTag(...)</c> chained after
    /// <see cref="WithPostgresEndpoint"/> still affects the tag the guard sees.
    /// </para>
    /// <para>
    /// The subscription is what warns about the exempt cases and what reports the failure while
    /// the resource is being started. It is not what makes the floor hold: a subscriber registered
    /// after this package runs afterwards, so the rule — stated once in
    /// <see cref="DescribePostgresEndpointFloor"/> — is applied again at the checkpoints Aspire
    /// never caches, in a run and while a publish serializes the resource alike. See
    /// <see cref="DescribeIncompatibleImage"/>.
    /// </para>
    /// <para>
    /// Custom images (anything whose <see cref="ContainerImageAnnotation.Image"/> is not
    /// the curated <see cref="DocumentDBContainerImageTags.Image"/>) are exempt with a
    /// single warning. Tags that do not match the strict <c>pg{NN}-X.Y.Z</c> pattern
    /// (e.g., <c>nightly</c>, <c>pg17-0.112.0-rc.1</c>) are also exempt with a single
    /// warning, so callers pinning custom builds or pre-releases are not surprised by an
    /// unactionable hard failure. A resource built from the caller's own Dockerfile is exempt
    /// on the same terms even when its image annotation names the curated image and a
    /// recognised tag, because the tag describes the build's starting point at best and the
    /// floor is a property of the published release. So is a digest-pinned reference, whose tag
    /// the runtime discards in favour of the digest.
    /// </para>
    /// </remarks>
    private static IResourceBuilder<DocumentDBServerResource> SubscribeMinimumPostgresImageGuard(
        this IResourceBuilder<DocumentDBServerResource> builder)
    {
        // Captured per-resource one-shot flag so unknown-tag / custom-image warnings
        // don't spam on every restart attempt. Hard-failure exceptions are deterministic
        // and intentionally re-thrown on each start attempt. Interlocked guard makes
        // the at-most-once property memory-safe even if a future Aspire orchestrator
        // dispatches BeforeResourceStartedEvent concurrently for the same resource.
        var warningLogged = 0;

        builder.ApplicationBuilder.Eventing.Subscribe<BeforeResourceStartedEvent>(
            builder.Resource,
            (evt, ct) =>
            {
                VerifyImageSeal(evt.Resource);

                var image = ResolveEffectiveImage(evt.Resource);
                if (image.Origin == DocumentDBImageOrigin.None)
                {
                    // Defensive: AddDocumentDB sets ContainerImageAnnotation eagerly via WithImage.
                    return Task.CompletedTask;
                }

                var logger = TryGetResourceLogger(evt, PostgresEndpointLoggerCategory);

                // Caller-built carve-out, judged before the repository because a Dockerfile build
                // may carry the curated repository and tag verbatim: what starts is the output of
                // that build, so the tag says nothing about whether the credential fix is in it.
                if (image.Origin == DocumentDBImageOrigin.DockerfileBuild)
                {
                    if (Interlocked.CompareExchange(ref warningLogged, 1, 0) == 0)
                    {
                        logger?.LogWarning(
                            "DocumentDB resource '{ResourceName}' builds its container image from a Dockerfile, " +
                            "so what it runs is not a published DocumentDB release however its image annotation " +
                            "'{Image}:{Tag}' reads. The v{MinVersion} minimum required by WithPostgresEndpoint() " +
                            "for credential parity is NOT enforced on Dockerfile builds.",
                            evt.Resource.Name,
                            image.Image,
                            image.Tag,
                            DocumentDBContainerImageTags.MinimumPostgresEndpointVersion);
                    }
                    return Task.CompletedTask;
                }

                // Custom-image carve-out: only enforce the floor on the curated
                // documentdb-local image. A fork using a different image name
                // (regardless of registry) is assumed to know what it is doing.
                if (image.Origin == DocumentDBImageOrigin.CustomRepository)
                {
                    if (Interlocked.CompareExchange(ref warningLogged, 1, 0) == 0)
                    {
                        logger?.LogWarning(
                            "DocumentDB resource '{ResourceName}' uses custom image '{Image}:{Tag}'. " +
                            "The v{MinVersion} minimum required by WithPostgresEndpoint() for credential parity " +
                            "is NOT enforced on custom images.",
                            evt.Resource.Name,
                            image.Image,
                            image.Tag,
                            DocumentDBContainerImageTags.MinimumPostgresEndpointVersion);
                    }
                    return Task.CompletedTask;
                }

                // A digest supersedes the tag at the runtime, so the tag says nothing about the
                // image that starts and the floor has nothing to check it against.
                if (image.Origin == DocumentDBImageOrigin.DigestPinned)
                {
                    if (Interlocked.CompareExchange(ref warningLogged, 1, 0) == 0)
                    {
                        logger?.LogWarning(
                            "DocumentDB resource '{ResourceName}' pins its image by digest '{Digest}', so the " +
                            "DocumentDB version it runs is not the one tag '{Tag}' names. The v{MinVersion} " +
                            "minimum required by WithPostgresEndpoint() for credential parity is NOT enforced " +
                            "on digest-pinned images.",
                            evt.Resource.Name,
                            image.Digest,
                            image.Tag ?? "<none>",
                            DocumentDBContainerImageTags.MinimumPostgresEndpointVersion);
                    }
                    return Task.CompletedTask;
                }

                if (image.KnownVersion is null)
                {
                    if (Interlocked.CompareExchange(ref warningLogged, 1, 0) == 0)
                    {
                        logger?.LogWarning(
                            "DocumentDB resource '{ResourceName}' uses image tag '{Tag}', which does not match " +
                            "the curated 'pg{{NN}}-X.Y.Z' pattern. The v{MinVersion} minimum required by " +
                            "WithPostgresEndpoint() for credential parity is NOT enforced on unrecognised tags.",
                            evt.Resource.Name,
                            image.Tag,
                            DocumentDBContainerImageTags.MinimumPostgresEndpointVersion);
                    }
                    return Task.CompletedTask;
                }

                if (DescribePostgresEndpointFloor(evt.Resource, image) is { } incompatible)
                {
                    throw incompatible;
                }

                return Task.CompletedTask;
            });

        return builder;
    }

    private static ILogger? TryGetResourceLogger(BeforeResourceStartedEvent evt, string fallbackCategoryName)
    {
        // Prefer per-resource logger so the message shows in the Aspire dashboard's
        // resource log pane. Fall back to a general host logger if the service is
        // not registered (shouldn't happen in 13.3.5, but defensive). The fallback
        // category is per-caller so a message routed through it is still attributable
        // to the feature that produced it.
        var resourceLoggerService = evt.Services.GetService<ResourceLoggerService>();
        if (resourceLoggerService is not null)
        {
            return resourceLoggerService.GetLogger(evt.Resource);
        }

        var loggerFactory = evt.Services.GetService<ILoggerFactory>();
        return loggerFactory?.CreateLogger(fallbackCategoryName);
    }

    /// <summary>
    /// Adds a named volume for the data folder to a DocumentDB container resource.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The bare DocumentDB container defaults <c>DATA_PATH</c> to <c>/data</c>. Up to and
    /// including DocumentDB v0.114-0 an unmounted <c>/data</c> is an ordinary directory in the
    /// container's writable layer, discarded when the container is removed. From v0.116-0 the
    /// image declares that path as a container <c>VOLUME</c>, so a run that mounts nothing there
    /// instead gets a fresh anonymous volume whose lifetime the container runtime controls (and
    /// which container removal can strand). On those images, mounting at the default
    /// <paramref name="targetPath"/> is what suppresses the anonymous volume: neither Docker nor
    /// Aspire can un-declare an image volume, so a non-default <paramref name="targetPath"/>
    /// leaves an unused anonymous volume behind at <c>/data</c> and the resource logs a warning
    /// at start.
    /// </para>
    /// <para>
    /// This helper mounts the volume at <paramref name="targetPath"/> and sets <c>DATA_PATH</c>
    /// to the same value so DocumentDB writes to the mounted directory. From v0.116-0 the
    /// container claims the directory with an exclusive <c>flock</c>, so a persisted data
    /// directory may back only one running container at a time; a second container that mounts it
    /// exits immediately with an explicit refusal instead of corrupting the directory. Earlier
    /// images have no such interlock, so concurrent use has to be avoided by construction.
    /// </para>
    /// <para>
    /// Reuse a cluster with the same PostgreSQL major. From <c>1.3.0</c> the image refuses a
    /// different major and rejects a <c>DATA_PATH</c> containing spaces, tabs, newlines,
    /// backslashes, <c>*</c>, <c>?</c> or <c>[</c>.
    /// </para>
    /// <para>
    /// The data directory must be writable. The entrypoint takes ownership of it (the container's
    /// <c>documentdb</c> runtime user) and PostgreSQL initialises and writes WAL there, so
    /// <paramref name="isReadOnly"/> is rejected rather than being allowed to fail at startup; before
    /// <c>1.0.0</c> that failure came a minute in, behind a misleading "PostgreSQL failed to start
    /// within 60 seconds" banner.
    /// </para>
    /// </remarks>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the volume. Defaults to an auto-generated name based on the application and resource names.</param>
    /// <param name="isReadOnly">Unsupported. DocumentDB requires a writable data directory; passing <see langword="true"/> throws.</param>
    /// <param name="targetPath">The target path inside the container. Defaults to /data to match the container default (and the path the image declares as a volume) when this helper is used. Canonicalized the way the container runtime resolves a path, so repeated separators and <c>.</c>/<c>..</c> segments are collapsed before the mount is created.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="isReadOnly"/> is <see langword="true"/>, or <paramref name="targetPath"/> is not an absolute container path below the root — including one that only resolves to the root, such as <c>/data/..</c>, and one that reaches above it, such as <c>/../data</c>, which the container runtime silently clamps onto <c>/data</c>.</exception>
    /// <example>
    /// <code>
    /// var server = builder.AddDocumentDB("documentdb")
    ///                     .WithDataVolume();
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> WithDataVolume(
        this IResourceBuilder<DocumentDBServerResource> builder,
        string? name = null,
        bool isReadOnly = false,
        string? targetPath = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Normalized first so a rejection message names the path the caller actually asked for,
        // and so an unusable path is reported as such rather than as a read-only complaint.
        targetPath = NormalizeDataTargetPath(targetPath, nameof(targetPath));

        if (isReadOnly)
        {
            throw new ArgumentException(ReadOnlyDataMountMessage(nameof(WithDataVolume), targetPath), nameof(isReadOnly));
        }

        return builder
            .WithVolume(name ?? VolumeNameGenerator.Generate(builder, "data"), targetPath, isReadOnly: false)
            .WithDocumentDBEnvironment(context =>
            {
                context.EnvironmentVariables[DataPathEnvVarName] = targetPath;
            });
    }

    /// <summary>
    /// Adds a bind mount for the data folder to a DocumentDB container resource.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Prefer <see cref="WithDataVolume"/> for most cases. Bind mounts are useful when you need
    /// direct access to the data files on the host filesystem, but the host directory has to be
    /// writable by the container's <c>documentdb</c> runtime user, which the entrypoint enforces
    /// by taking ownership of the directory's contents.
    /// </para>
    /// <para>
    /// The bare DocumentDB container defaults <c>DATA_PATH</c> to <c>/data</c>. This helper mounts
    /// the directory at <c>/data</c> — the container default, and the path DocumentDB v0.116-0 and
    /// later declare as an image volume, so no anonymous volume is created — and sets
    /// <c>DATA_PATH</c> to the same value so DocumentDB writes to the mounted directory. On those
    /// images the directory is also claimed with an exclusive <c>flock</c> and can back only one
    /// running container at a time.
    /// </para>
    /// <para>
    /// Point the mount at a directory that is empty or holds an existing DocumentDB cluster
    /// of the same PostgreSQL major. From <c>1.3.0</c> the image checks that major at startup.
    /// A directory that contains anything else (a stray <c>.gitkeep</c> or <c>.DS_Store</c> is
    /// enough) is refused, not cleaned: the container logs <c>Directory /data exists but doesn't
    /// appear to contain a valid PostgreSQL data directory</c>, never starts PostgreSQL, and exits
    /// non-zero; before <c>1.0.0</c> only a minute later, behind the "PostgreSQL failed to start
    /// within 60 seconds" banner.
    /// </para>
    /// <para>
    /// <paramref name="isReadOnly"/> is rejected: PostgreSQL cannot initialise or run against a
    /// read-only data directory, and before <c>1.0.0</c> the container would spend a minute failing
    /// with a misleading "PostgreSQL failed to start within 60 seconds" banner.
    /// </para>
    /// <para>
    /// A bind mount only carries a PostgreSQL data directory on a container runtime that applies
    /// ownership changes to the mounted host path immediately. PostgreSQL refuses to start unless
    /// the data directory is already owned by the user starting the postmaster, and the container
    /// entrypoint establishes that by running <c>chown</c> on <c>DATA_PATH</c> milliseconds before
    /// starting it. Docker Desktop applies that <c>chown</c> asynchronously — measured on macOS
    /// with VirtioFS, and expected on its Windows and Linux hosts, which share the same
    /// file-sharing design — so the postmaster reads the previous owner and aborts with
    /// <c>data directory "/data" has wrong ownership</c>. A first run hides this behind the seconds
    /// <c>initdb</c> spends between the two steps, so the container comes up once and then fails
    /// every restart, with the data intact on the host but unreadable. Nothing in the application
    /// model can order that runtime's <c>chown</c>; use <see cref="WithDataVolume"/> there, whose
    /// storage lives inside the runtime's own filesystem and is unaffected. A bind mount on a
    /// native container engine is an ordinary mount and restarts normally.
    /// </para>
    /// </remarks>
    /// <param name="builder">The resource builder.</param>
    /// <param name="source">The source directory on the host to mount into the container.</param>
    /// <param name="isReadOnly">Unsupported. DocumentDB requires a writable data directory; passing <see langword="true"/> throws.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="isReadOnly"/> is <see langword="true"/>.</exception>
    /// <example>
    /// <code>
    /// var server = builder.AddDocumentDB("documentdb")
    ///                     .WithDataBindMount("./data/documentdb");
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> WithDataBindMount(this IResourceBuilder<DocumentDBServerResource> builder, string source, bool isReadOnly = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(source);

        const string targetPath = DefaultMountedDataPath;

        if (isReadOnly)
        {
            throw new ArgumentException(ReadOnlyDataMountMessage(nameof(WithDataBindMount), targetPath), nameof(isReadOnly));
        }

        return builder
            .WithBindMount(source, targetPath, isReadOnly: false)
            .WithDocumentDBEnvironment(context =>
            {
                context.EnvironmentVariables[DataPathEnvVarName] = targetPath;
            });
    }

    private static string ReadOnlyDataMountMessage(string methodName, string targetPath) =>
        $"{methodName}(isReadOnly: true) is not supported: DocumentDB requires a writable data " +
        $"directory. The container entrypoint takes ownership of '{targetPath}' and lets " +
        $"PostgreSQL initialise and write WAL there, so a read-only mount fails at startup. " +
        $"DocumentDB 1.0.0 stops at once with a 'Read-only file system' error; older " +
        $"images fail about a minute in behind the misleading banner 'PostgreSQL failed to start " +
        $"within 60 seconds' (the real cause, 'initdb: error: could not change permissions of " +
        $"directory \"{targetPath}\": Read-only file system', is buried in interleaved container logs). " +
        $"Recovery: mount the data directory writable, and mount read-only content elsewhere — " +
        $"for example WithInitData(...), which mounts seed scripts read-only at " +
        $"'{InitDataMountPath}'.";

    /// <summary>
    /// Validates and canonicalizes the container path a data mount targets. Container paths are
    /// always Linux-style absolute paths; a relative or empty path would be rejected by the
    /// container runtime with an opaque mount error, and the container root cannot be a mount
    /// target at all.
    /// </summary>
    private static string NormalizeDataTargetPath(string? targetPath, string parameterName)
    {
        if (targetPath is null)
        {
            return DefaultMountedDataPath;
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException(
                "The DocumentDB data target path cannot be empty or whitespace. Omit the argument to " +
                $"use the container default '{DefaultMountedDataPath}'.",
                parameterName);
        }

        return ClassifyContainerPath(targetPath, out var canonical) switch
        {
            ContainerPathProblem.None => canonical,

            ContainerPathProblem.NotAbsolute => throw new ArgumentException(
                $"The DocumentDB data target path '{targetPath}' must be an absolute path inside the " +
                $"container (starting with '/'), because it is used both as the mount target and as the " +
                $"container's DATA_PATH. Omit the argument to use the container default " +
                $"'{DefaultMountedDataPath}'.",
                parameterName),

            ContainerPathProblem.EscapesRoot => throw new ArgumentException(
                $"The DocumentDB data target path '{targetPath}' reaches above the container root. " +
                $"There is nothing above '/', so the container runtime silently clamps the target to " +
                $"'{canonical}' — the mount would land somewhere other than the path written here. " +
                $"Write the resolved path instead, or omit the argument to use the container default " +
                $"'{DefaultMountedDataPath}'.",
                parameterName),

            _ => throw new ArgumentException(
                $"The DocumentDB data target path '{targetPath}' resolves to the container root '/', " +
                $"which cannot be a mount target. The container runtime collapses '.' and '..' segments " +
                $"before mounting, so an alias such as '/data/..' is the root itself. Omit the argument " +
                $"to use the container default '{DefaultMountedDataPath}'.",
                parameterName),
        };
    }

    /// <summary>
    /// Why an absolute container path could not be used as a mount target or data directory as
    /// written.
    /// </summary>
    private enum ContainerPathProblem
    {
        /// <summary>The path canonicalized to itself.</summary>
        None,

        /// <summary>The path is empty or does not start with '/'.</summary>
        NotAbsolute,

        /// <summary>
        /// The path's '..' segments reached above the container root and were clamped there. The
        /// canonical path is still produced, because that is what the runtime mounts.
        /// </summary>
        EscapesRoot,

        /// <summary>The path canonicalizes to the container root '/'.</summary>
        IsRoot,
    }

    /// <summary>
    /// Canonicalizes an absolute Linux container path the way the container runtime resolves one
    /// before mounting: repeated separators collapse, <c>.</c> segments drop out, <c>..</c>
    /// segments remove the preceding one, and a <c>..</c> at the root is clamped to the root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every storage comparison runs on canonical paths, because Docker compares the resolved
    /// path and not the string the caller wrote: <c>/data</c>, <c>//data/</c>, <c>/foo/../data</c>
    /// and <c>/../data</c> are one and the same mount destination — verified against the daemon,
    /// which reports <c>Duplicate mount point: /data</c> for any two of them and inspects all of
    /// them back as <c>/data</c>. Comparing them as written would let an alias slip past the
    /// duplicate, read-only and shared-storage rules.
    /// </para>
    /// <para>
    /// Clamping is reported rather than hidden. A caller who writes <c>/../data</c> and a runtime
    /// that mounts <c>/data</c> disagree about where the storage lands, so the canonical path is
    /// produced (it is what really happens) <em>and</em> <see cref="ContainerPathProblem.EscapesRoot"/>
    /// is returned so the caller can refuse the spelling.
    /// </para>
    /// <para>
    /// A path that collapses to the root is reported separately: the daemon refuses it outright
    /// (<c>invalid mount config for type "volume": invalid specification: destination can't be
    /// '/'</c>), and the root cannot hold a PostgreSQL cluster.
    /// </para>
    /// <para>
    /// Only <c>/</c> separates segments. A backslash is an ordinary character in a Linux file
    /// name, so a Windows-style path is not absolute here and is reported as such.
    /// </para>
    /// </remarks>
    private static ContainerPathProblem ClassifyContainerPath(string? path, out string canonical)
    {
        canonical = string.Empty;

        if (string.IsNullOrEmpty(path) || path[0] != '/')
        {
            return ContainerPathProblem.NotAbsolute;
        }

        var segments = new List<string>();
        var escapedRoot = false;

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || string.Equals(segment, ".", StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                if (segments.Count == 0)
                {
                    // The runtime clamps here rather than failing, so canonicalization continues.
                    escapedRoot = true;
                    continue;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        if (segments.Count == 0)
        {
            return ContainerPathProblem.IsRoot;
        }

        canonical = "/" + string.Join('/', segments);
        return escapedRoot ? ContainerPathProblem.EscapesRoot : ContainerPathProblem.None;
    }

    /// <summary>
    /// The container path a mount really lands on, or <see langword="null"/> when the runtime
    /// would refuse the target outright (relative, or collapsing to the root). A target that only
    /// needed clamping resolves to the clamped path, because that is the destination the runtime
    /// creates.
    /// </summary>
    private static string? ResolveMountTarget(ContainerMountAnnotation mount) =>
        ClassifyContainerPath(mount.Target, out var canonical) is ContainerPathProblem.None or ContainerPathProblem.EscapesRoot
            ? canonical
            : null;

    /// <summary>
    /// Whether a mount lands on <paramref name="canonicalPath"/> once the container runtime has
    /// resolved the raw target.
    /// </summary>
    private static bool TargetsContainerPath(ContainerMountAnnotation mount, string canonicalPath) =>
        string.Equals(ResolveMountTarget(mount), canonicalPath, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="canonicalDataPath"/> is inside — or is — the directory a mount on
    /// <paramref name="canonicalTarget"/> supplies. Both paths are canonical, and the comparison
    /// is made on segment boundaries so <c>/datastore</c> is not treated as living under
    /// <c>/data</c>.
    /// </summary>
    private static bool BacksContainerPath(string canonicalTarget, string canonicalDataPath) =>
        string.Equals(canonicalTarget, canonicalDataPath, StringComparison.Ordinal) ||
        (canonicalDataPath.Length > canonicalTarget.Length &&
         canonicalDataPath[canonicalTarget.Length] == '/' &&
         canonicalDataPath.StartsWith(canonicalTarget, StringComparison.Ordinal));

    // Host paths are compared case-sensitively only where the platform's filesystem is,
    // so a bind mount reused as "C:\Data" and "c:\data" is still recognised as shared.
    private static readonly StringComparison HostPathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Canonicalizes a bind mount's host path with host semantics, so aliases of one directory
    /// compare equal: <c>/srv/documentdb</c>, <c>/srv/documentdb/</c>, <c>/srv/documentdb/.</c>
    /// and <c>/srv/documentdb/../documentdb</c> are the same host directory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Aspire fully qualifies a relative bind source against the AppHost directory but leaves a
    /// rooted one exactly as written, so <c>.</c> and <c>..</c> segments survive into the model
    /// and have to be resolved here. <see cref="Path.GetFullPath(string)"/> is the host's own
    /// resolution and needs no filesystem access.
    /// </para>
    /// <para>
    /// Symbolic links are deliberately not resolved, and that is a bounded limitation rather than
    /// an oversight. Resolving one needs the whole path to exist on the machine building the model
    /// — <see cref="Directory.ResolveLinkTarget(string, bool)"/> throws for a path that does not,
    /// and resolves no intermediate link component of a longer path — and a bind source routinely
    /// does not exist there: the daemon may be in a VM or on another machine entirely, and a
    /// publish has no daemon at all. Resolving what does exist locally would also make the emitted
    /// container command, and therefore the manifest, depend on the publishing machine's
    /// filesystem, which is the one property this package's manifest handling is built to avoid.
    /// Two bind sources that name one directory only through a link are therefore compared as
    /// written and treated as different storage. The container's own <c>realpath</c> still resolves
    /// links inside the image at runtime, Docker resolves the bind source on the daemon side, and
    /// the <c>0.116.0</c> data-directory interlock still refuses two clusters on one directory, so
    /// what is lost is the early diagnosis and not the protection.
    /// </para>
    /// </remarks>
    private static string CanonicalizeHostPath(string source)
    {
        try
        {
            var trimmed = source.TrimEnd('/', '\\');
            // Trimming a rooted path down to nothing ("/" or "C:\") leaves no path to resolve.
            return Path.GetFullPath(trimmed.Length == 0 ? source : trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            // An unresolvable spelling is compared as written rather than crashing the guard.
            return source;
        }
    }

    /// <summary>
    /// The host directory a bind-mounted data directory really occupies: the mount source with the
    /// part of <c>DATA_PATH</c> that falls below the mount target appended, canonicalized with host
    /// semantics.
    /// </summary>
    /// <remarks>
    /// A bind mount is a window onto the host filesystem, so where the cluster lands is a single
    /// host path and not the (source, subdirectory) pair it was written as. Binding
    /// <c>/srv/documentdb</c> at <c>/data</c> with <c>DATA_PATH=/data/cluster</c> and binding
    /// <c>/srv/documentdb/cluster</c> at <c>/data</c> put their clusters in the same place, and
    /// comparing the pairs rather than the path would miss it.
    /// </remarks>
    private static string CanonicalizeHostDataDirectory(string source, string containerSubpath)
    {
        if (containerSubpath.Length == 0)
        {
            return CanonicalizeHostPath(source);
        }

        // The subpath is a container path; its separators become the host's on the way through.
        var hostSubpath = containerSubpath.Replace('/', Path.DirectorySeparatorChar);

        try
        {
            return CanonicalizeHostPath(Path.Combine(CanonicalizeHostPath(source), hostSubpath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            // Same fallback as CanonicalizeHostPath: compare what was written rather than crash.
            return source + Path.DirectorySeparatorChar + hostSubpath;
        }
    }

    /// <summary>
    /// Installs the data-storage guard: a final environment callback and a final command-line
    /// callback that reject data-directory configurations the DocumentDB Local container cannot
    /// use, before the container is created and fails with a misleading message.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Covers these unsupported shapes, including mounts added with the raw Aspire APIs
    /// (<c>WithVolume</c> / <c>WithBindMount</c>) rather than <see cref="WithDataVolume"/> or
    /// <see cref="WithDataBindMount"/>:
    /// </para>
    /// <list type="bullet">
    /// <item><description>a mount target that reaches above the container root — the runtime
    /// silently clamps it, so the mount lands somewhere other than the path that was
    /// written;</description></item>
    /// <item><description>a read-only mount backing the data path — PostgreSQL cannot initialise
    /// or write there, and before <c>1.0.0</c> the container burns 60 seconds before reporting an
    /// unrelated-looking timeout;</description></item>
    /// <item><description>two mounts on the same backing target — the container runtime rejects
    /// duplicate mount targets;</description></item>
    /// <item><description>a data directory shared with another DocumentDB resource's data
    /// directory — two PostgreSQL instances on one data directory corrupt it;</description></item>
    /// <item><description>a <c>-d</c> / <c>--data-path</c> command-line argument, which is a
    /// second, unmodelled channel for the same setting.</description></item>
    /// <item><description>a <c>PASSWORD_FILE</c> or <c>--password-file</c> setting that
    /// conflicts with the supplied password on Local images from <c>1.3.0</c>.</description></item>
    /// </list>
    /// <para>
    /// The shared-directory rule is version-sensitive. From
    /// <see cref="DocumentDBContainerImageTags.MinimumDeclaredDataVolumeVersion"/> the entrypoint
    /// claims the directory with an exclusive <c>flock</c>, so the container that starts second
    /// refuses to start; when one of the two resources is started by hand
    /// (<see cref="ResourceBuilderExtensions.WithExplicitStart{T}"/>) the pair may never overlap
    /// and the combination is reported as a warning. Older, unrecognised, and custom images — and
    /// images built from the caller's own Dockerfile, whatever their annotations say — are not
    /// known to hold that lock: simultaneous access is not refused, it silently corrupts, so there
    /// the combination stays a hard failure regardless of explicit start.
    /// </para>
    /// <para>
    /// It also warns once when the data mount does not cover <c>/data</c> on an image known to
    /// declare that path as a container <c>VOLUME</c>: neither Docker nor Aspire can un-declare an
    /// image volume, so the only way to suppress the anonymous volume the runtime would otherwise
    /// create is to mount the caller's storage on that exact path. Images that declare no volume
    /// (at or below <c>0.114.0</c>), unrecognised tags, custom images and caller-owned Dockerfile
    /// builds produce no such warning, because for them an unmounted <c>/data</c> is just a
    /// directory in the container layer.
    /// </para>
    /// <para>
    /// The guard runs <em>inside</em> the resource's real configuration pipeline rather than
    /// beside it. Both callbacks observe the final <c>DATA_PATH</c> and the final argument list,
    /// including values produced by dynamic callbacks, whatever the call order. The environment
    /// callback replaces <c>DATA_PATH</c> with the single canonical string it validated — and sets
    /// it even when nothing else did — so the container is guaranteed to receive exactly the
    /// directory that was judged, whatever default its image would otherwise have applied. Aspire
    /// caches each callback's result for the lifetime of a run and re-evaluates it on restart, so a
    /// stateful callback is evaluated once and the guard and the container cannot disagree.
    /// </para>
    /// <para>
    /// Being last is established and then verified, in two different ways for the two pipelines.
    /// The environment callback is appended when <see cref="BeforeStartEvent"/> is published, which
    /// is before Aspire gathers anything but before
    /// <see cref="Lifecycle.IDistributedApplicationLifecycleHook.BeforeStartAsync"/> and before any
    /// later <see cref="BeforeStartEvent"/> subscriber, either of which may append more callbacks.
    /// It is therefore moved back to the end of its pipeline when
    /// <see cref="BeforeResourceStartedEvent"/> is published, the last phase Aspire offers before
    /// the container's environment is gathered. Anything that appends after <em>that</em> — a
    /// <see cref="BeforeResourceStartedEvent"/> subscriber registered after <c>AddDocumentDB</c>,
    /// or a lifecycle hook in publish mode, where no per-resource event is published — is caught by
    /// the callback itself, which checks that it is still the last of its kind and fails the
    /// resource rather than validating a configuration something else can still change.
    /// </para>
    /// <para>
    /// The command-line rule is a step of the resource's terminal command-line guard
    /// (<see cref="EnsureTerminalGuard"/>) rather than a callback of its own, and gets
    /// the same three-phase treatment and the same fail-closed check from it. One callback for the
    /// whole package is what makes that expressible: the OpenTelemetry gateway wrapper also has to
    /// be the last word on the command line, and two callbacks that each demanded the last position
    /// would be an impossible requirement rather than a check. The storage rule runs first among
    /// the steps, on the caller's own arguments, because it models the container entrypoint's
    /// <c>--option value</c> grammar and the wrapper turns the list into a <c>/bin/bash -c</c>
    /// command line; it is then re-checked on the finished list, past the wrapper prefix, so the
    /// last thing that runs has judged both rules.
    /// </para>
    /// </remarks>
    private static IResourceBuilder<DocumentDBServerResource> SubscribeDataStorageGuard(
        this IResourceBuilder<DocumentDBServerResource> builder)
    {
        var resource = builder.Resource;
        var coordinator = DataStorageCoordinator.For(builder.ApplicationBuilder);

        var commandLineGuard = EnsureTerminalGuard(builder);
        commandLineGuard.AddCommandLineStep(
            TerminalCommandLineDataStorageRank,
            state => RejectReservedEntrypointArguments(resource, state.Args));
        commandLineGuard.AddCommandLineValidation(
            state => RejectReservedEntrypointArguments(resource, CallerArguments(state)));

        // Installed before AddDocumentDB returns, not at the first lifecycle phase. Aspire records
        // each callback's result the first time a pipeline is gathered and then takes the last
        // annotation's recording as the answer for the rest of the run, so a callback that appears
        // after a gather does not add to that answer — it replaces it, and every value recorded
        // while it did not exist is dropped. A subscriber registered before AddDocumentDB gathers
        // the environment while BeforeStartEvent is being published, which is before this
        // package's own subscriber for that event runs, so installing there would have lost
        // USERNAME, PASSWORD and every other value the resource had already produced. The lifecycle
        // phases below only move this same annotation instance back to the end of its pipeline and
        // attach the services the advisory warnings log to; none of them introduces a callback a
        // gather has not already seen.
        InstallDataStorageGuard(resource, coordinator, services: null);

        builder.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((evt, _) =>
        {
            InstallDataStorageGuard(resource, coordinator, evt.Services);
            return Task.CompletedTask;
        });

        // Two later phases, because no single one covers every shape of resource. Endpoints are
        // allocated before any container object is created, on every path including the delayed
        // creation an explicitly started container with a persistent lifetime takes; the
        // per-resource start event is the last phase before an ordinary container's configuration
        // is built. Re-appending at either puts the guard after anything a lifecycle hook or a
        // later BeforeStartEvent subscriber added.
        builder.ApplicationBuilder.Eventing.Subscribe<ResourceEndpointsAllocatedEvent>(resource, (evt, _) =>
        {
            InstallDataStorageGuard(resource, coordinator, evt.Services);
            return Task.CompletedTask;
        });

        builder.ApplicationBuilder.Eventing.Subscribe<BeforeResourceStartedEvent>(resource, (evt, _) =>
        {
            InstallDataStorageGuard(resource, coordinator, evt.Services);
            return Task.CompletedTask;
        });

        return builder;
    }

    /// <summary>
    /// The arguments the container entrypoint itself receives: everything past the OpenTelemetry
    /// wrapper prefix when that wrapper is in place, and the whole list otherwise.
    /// </summary>
    /// <remarks>
    /// The prefix is identified by the exact script instance this evaluation inserted, so a list
    /// the wrapper does not actually own is scanned whole and left for
    /// <see cref="ValidateOpenTelemetryGatewayCommand"/> to report — no rule is skipped on the
    /// strength of a shape that is already wrong.
    /// </remarks>
    private static IEnumerable<object> CallerArguments(TerminalCommandLineState state) =>
        state.WrapperScript is { } script &&
        state.Args.Count >= 3 &&
        ReferenceEquals(state.Args[1], script)
            ? state.Args.Skip(3)
            : state.Args;

    /// <summary>
    /// Appends the guard's environment callback to <paramref name="resource"/>, or moves the one
    /// already installed back to the end of its pipeline.
    /// </summary>
    /// <remarks>
    /// Moving re-uses the same annotation instance, so Aspire's per-callback result cache is
    /// untouched and the guard is still evaluated exactly once per run. The command-line half is
    /// owned by the terminal command-line guard, which moves itself at the same phases.
    /// </remarks>
    private static void InstallDataStorageGuard(
        DocumentDBServerResource resource,
        DataStorageCoordinator coordinator,
        IServiceProvider? services)
    {
        if (resource.Annotations.OfType<DataStorageGuardAnnotation>().LastOrDefault() is { } installed)
        {
            installed.Services ??= services;
            MoveToEnd(resource, installed.Environment);
            return;
        }

        // One-shot so restart attempts don't repeat advisory warnings. Hard failures are
        // deterministic and intentionally re-thrown on every start attempt.
        var sharedStorageWarningLogged = 0;
        var declaredVolumeWarningLogged = 0;

        DataStorageGuardAnnotation? guard = null;
        EnvironmentCallbackAnnotation? environmentCallback = null;

        environmentCallback = new EnvironmentCallbackAnnotation(async context =>
        {
            EnsureGuardRunsLast(resource, environmentCallback!, "environment");

            // The image treats an empty PASSWORD_FILE as unset. A deferred path must stay
            // opaque to the guard, including when publishing a manifest.
            if (context.EnvironmentVariables.TryGetValue(PasswordFileEnvVarName, out var passwordFile) &&
                passwordFile is not (null or ""))
            {
                RejectConflictingPasswordFile(resource);
            }

            RejectMountTargetsThatEscapeContainerRoot(resource);

            var dataPath = await CanonicalizeEffectiveDataPathAsync(resource, context).ConfigureAwait(false);
            if (dataPath is null)
            {
                // Publish mode with a deferred DATA_PATH: the manifest carries an expression, not
                // a path, and there is nothing here that can be compared with a mount target. The
                // seal is still recorded, because "this resource mounts nothing" is exactly the
                // observation a mount added afterwards would contradict.
                guard!.Seal = CaptureDataStorageSeal(resource, dataPath: null);
                return;
            }

            var (backingTarget, backingMounts) = SelectBackingMount(resource, dataPath);

            if (backingMounts.FirstOrDefault(mount => mount.IsReadOnly) is { } readOnlyMount)
            {
                throw new InvalidOperationException(ReadOnlyDataStorageMessage(resource, dataPath, backingTarget!, readOnlyMount));
            }

            if (backingMounts.Count > 1)
            {
                throw new InvalidOperationException(
                    $"DocumentDB resource '{resource.Name}' has {backingMounts.Count} mounts on " +
                    $"'{backingTarget}', the directory that backs its data directory " +
                    $"('{dataPath}'). The container runtime rejects duplicate mount targets — it " +
                    $"resolves '.', '..' and repeated separators first, so two different spellings " +
                    $"of one path collide — and the container would fail to be created. Recovery: " +
                    $"configure the data directory once — call either WithDataVolume(...) or " +
                    $"WithDataBindMount(...), not both, and do not add a second volume or bind " +
                    $"mount on the same path.");
            }

            var dataMount = backingMounts.Count == 1 ? backingMounts[0] : null;

            if (dataMount is not null && dataMount.Source is not null)
            {
                ClaimDataStorage(coordinator, resource, dataMount, backingTarget!, dataPath, context, ref sharedStorageWarningLogged);
            }

            if (!string.Equals(dataPath, DefaultMountedDataPath, StringComparison.Ordinal) &&
                ResolvesToDataVolumeAwareImage(resource) &&
                !resource.Annotations.OfType<ContainerMountAnnotation>().Any(mount => TargetsContainerPath(mount, DefaultMountedDataPath)) &&
                Interlocked.CompareExchange(ref declaredVolumeWarningLogged, 1, 0) == 0)
            {
                TryGetStorageLogger(resource, context)?.LogWarning(
                    "DocumentDB resource '{ResourceName}' stores data at '{DataPath}', but its " +
                    "image (v{Version} or later) declares '{DefaultDataPath}' as a container " +
                    "volume. Neither Docker nor Aspire can un-declare an image volume, so the " +
                    "runtime creates an unused anonymous volume on that declared path on every " +
                    "run, and container removal can strand it. Leave the data target path at its " +
                    "default to avoid this.",
                    resource.Name,
                    dataPath,
                    DocumentDBContainerImageTags.MinimumDeclaredDataVolumeVersion,
                    DefaultMountedDataPath);
            }

            guard!.Seal = CaptureDataStorageSeal(resource, dataPath);
        });

        guard = new DataStorageGuardAnnotation(environmentCallback) { Services = services };
        resource.Annotations.Add(guard);
        resource.Annotations.Add(environmentCallback);
    }

    /// <summary>
    /// Adds one of this package's own environment callbacks and puts the package's callbacks back
    /// at the end of their pipelines.
    /// </summary>
    /// <remarks>
    /// The guards are installed while <c>AddDocumentDB</c> runs, so every configuration API called
    /// afterwards would otherwise append behind them. Re-taking the last position here keeps the
    /// two requirements they are built on — being installed before anything can gather, and being
    /// the last word once it has — true at the same time, for every call order.
    /// </remarks>
    private static IResourceBuilder<DocumentDBServerResource> WithDocumentDBEnvironment(
        this IResourceBuilder<DocumentDBServerResource> builder,
        Action<EnvironmentCallbackContext> callback)
    {
        builder.WithEnvironment(callback);
        RetakePackageCallbackPositions(builder.Resource);

        return builder;
    }

    /// <summary>
    /// Puts every callback this package owns back at the end of its pipeline, when the resource is
    /// far enough through <c>AddDocumentDB</c> to have them.
    /// </summary>
    private static void RetakePackageCallbackPositions(DocumentDBServerResource resource)
    {
        if (resource.Annotations.OfType<TerminalGuardAnnotation>().LastOrDefault() is { } guard)
        {
            RetakeTerminalGuardPositions(resource, guard);
        }
    }

    /// <summary>
    /// Fails the resource when something appended an environment callback after the guard's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The guard's answer is only worth anything if nothing can change the configuration after it.
    /// It is appended at <see cref="BeforeStartEvent"/> and moved back to the end at
    /// <see cref="BeforeResourceStartedEvent"/>, which covers lifecycle hooks and later
    /// <see cref="BeforeStartEvent"/> subscribers; a subscriber that appends later still — or, in
    /// publish mode, any lifecycle hook, because no per-resource event is published there — would
    /// otherwise be able to move the data directory past every rule.
    /// </para>
    /// <para>
    /// The command-line pipeline has the same rule, enforced once for the whole package by
    /// <see cref="EnsureTerminalCallbackRunsLast{TAnnotation}"/>, because the storage rules and the
    /// OpenTelemetry gateway wrapper share one terminal callback there.
    /// </para>
    /// <para>
    /// That is reported rather than tolerated. No value is included in the message: the point is
    /// the shape of the configuration, and the callback that ran last may well be carrying a
    /// secret.
    /// </para>
    /// </remarks>
    private static void EnsureGuardRunsLast(
        DocumentDBServerResource resource,
        EnvironmentCallbackAnnotation guardCallback,
        string pipeline)
    {
        var last = resource.Annotations.OfType<EnvironmentCallbackAnnotation>().LastOrDefault();
        if (ReferenceEquals(last, guardCallback))
        {
            return;
        }

        throw new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' has a later {pipeline} callback registered after " +
            $"its data-storage guard, so the guard cannot be sure the configuration it checked is the " +
            $"one the container receives — Aspire records each callback's result the first time it " +
            $"runs and then takes the last callback's recording as the answer for the rest of the " +
            $"run. The guard is installed while AddDocumentDB runs and moved back to the end of its " +
            $"pipeline by every DocumentDB configuration API and at every lifecycle phase the run " +
            $"offers, so a callback that is still behind it was either added after the last of those " +
            $"phases — from an IDistributedApplicationLifecycleHook, or from a subscriber registered " +
            $"after AddDocumentDB — or added with a raw Aspire API (WithEnvironment(...), " +
            $"WithArgs(...)) and then read before the application started, by a subscriber registered " +
            $"before AddDocumentDB. The resource is failed instead of being started on an unchecked " +
            $"data directory. Recovery: finish building the application model before anything reads " +
            $"this resource's configuration, and register a subscriber that does read it after " +
            $"AddDocumentDB rather than before, so this package has put its callbacks back in the " +
            $"last position first.");
    }

    /// <summary>
    /// Carries the guard's own environment callback so a later phase can move it back to the end
    /// of its pipeline without re-creating it.
    /// </summary>
    private sealed class DataStorageGuardAnnotation(
        EnvironmentCallbackAnnotation environment) : IResourceAnnotation
    {
        public EnvironmentCallbackAnnotation Environment { get; } = environment;

        /// <summary>
        /// What the storage rules judged, or <see langword="null"/> before they have run.
        /// </summary>
        public DataStorageSeal? Seal { get; set; }

        /// <summary>
        /// The AppHost's services, captured from whichever event installed or re-established the
        /// guard, so its advisory warnings can reach a logger that is really wired up.
        /// </summary>
        public IServiceProvider? Services { get; set; }
    }

    /// <summary>
    /// Everything the data-storage rules read, as it stood when they produced the verdict Aspire
    /// recorded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The storage counterpart of <see cref="TerminalConfigurationSeal"/>, and it exists for the
    /// same reason: Aspire evaluates each callback annotation at most once per run and reuses the
    /// recorded result afterwards. Storage is the sharpest form of that problem, because a volume
    /// or bind mount is a plain annotation: adding one after the environment pipeline has been
    /// gathered — from an <see cref="Lifecycle.IDistributedApplicationLifecycleHook"/>, or from any
    /// subscriber that builds the configuration through the public
    /// <see cref="ExecutionConfigurationBuilder"/> first — changes what the container really
    /// mounts without running a single line of this package's code again. A read-only mount over
    /// the data directory added that way would start a container DocumentDB cannot initialise, and
    /// a shared volume added that way would put two clusters on one directory.
    /// </para>
    /// <para>
    /// It is a second recording rather than more fields on the command-line seal because the two
    /// are made at different moments — the storage rules answer in the environment pipeline, which
    /// a caller can gather on its own — but there is still one authority: both are compared by
    /// <see cref="VerifyTerminalConfigurationSeal"/>, from the same two uncached checkpoints.
    /// </para>
    /// <para>
    /// Everything the verdict depends on is recorded: the mounts themselves, by value rather than
    /// by instance so that re-declaring the same storage is not reported as a change and so that a
    /// bare reordering is not either; the membership of the two callback pipelines that can still
    /// set <c>DATA_PATH</c> or pass a reserved data-path argument, and of the
    /// container-runtime-argument pipeline, whose callbacks run between the run's checkpoint and
    /// the gather it protects; the explicit-start setting, which is what decides whether sharing a
    /// directory is a warning or a failure; and the image, because holding the data directory's
    /// lock is a property of the release.
    /// </para>
    /// </remarks>
    private sealed record DataStorageSeal(
        System.Collections.Immutable.ImmutableArray<string> Mounts,
        System.Collections.Immutable.ImmutableArray<EnvironmentCallbackAnnotation> EnvironmentCallbacks,
        System.Collections.Immutable.ImmutableArray<CommandLineArgsCallbackAnnotation> CommandLineCallbacks,
        System.Collections.Immutable.ImmutableArray<ContainerRuntimeArgsCallbackAnnotation> RuntimeCallbacks,
        bool ExplicitlyStarted,
        DocumentDBEffectiveImage Image,
        string? DataPath);

    private static DataStorageSeal CaptureDataStorageSeal(DocumentDBServerResource resource, string? dataPath) =>
        new(
            CaptureDataStorageMounts(resource),
            [.. resource.Annotations.OfType<EnvironmentCallbackAnnotation>()],
            [.. resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>()],
            [.. resource.Annotations.OfType<ContainerRuntimeArgsCallbackAnnotation>()],
            resource.Annotations.OfType<ExplicitStartupAnnotation>().Any(),
            ResolveEffectiveImage(resource),
            dataPath);

    /// <summary>
    /// The resource's mounts as the storage rules see them: what each one is, where it comes from,
    /// where it lands and whether it is writable, in a fixed order.
    /// </summary>
    /// <remarks>
    /// By value, because a mount annotation carries no identity worth comparing: replacing one
    /// with an identical one leaves the container mounting exactly the same storage, and none of
    /// the rules reads the order they were declared in. Sorting is what makes that true of a
    /// reordering as well, while still distinguishing a duplicate from a single mount — two mounts
    /// on one target is itself a failure the rules report.
    /// </remarks>
    private static System.Collections.Immutable.ImmutableArray<string> CaptureDataStorageMounts(IResource resource) =>
        [.. resource.Annotations.OfType<ContainerMountAnnotation>()
            .Select(DescribeMountForSeal)
            .OrderBy(description => description, StringComparer.Ordinal)];

    private static string DescribeMountForSeal(ContainerMountAnnotation mount) =>
        string.Create(
            CultureInfo.InvariantCulture,
            // An anonymous volume has no source at all, which is not the same as an empty one.
            $"{(int)mount.Type}\u0000{(mount.Source is null ? "-" : "+" + mount.Source)}\u0000{mount.Target}\u0000{(mount.IsReadOnly ? "ro" : "rw")}");

    /// <summary>
    /// Everything about a resource that decides what its manifest entry says, recorded so that a
    /// change made while the entry is being written can be detected.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Aspire's container writer emits the image, the entrypoint and the mounts before it
    /// evaluates the environment callbacks, and the bindings after them. A callback that mutates
    /// the model from inside that evaluation therefore lands on both sides of the entry at once:
    /// the fields already written describe the resource as it was, the fields written afterwards
    /// describe it as it became, and every check this package ran before delegating judged a third
    /// thing again.
    /// </para>
    /// <para>
    /// Only what is safety-relevant is recorded. Mounts are compared by value and in a fixed order,
    /// exactly as <see cref="DataStorageSeal"/> compares them, so re-declaring identical storage or
    /// merely reordering it is not reported — neither changes a byte of the entry, because the
    /// mounts were written before the callback ran. Endpoints are compared in declaration order,
    /// because they are written after the callbacks and their order is the order of the manifest's
    /// own binding keys.
    /// </para>
    /// <para>
    /// The image is recorded twice, because the two recordings answer different questions.
    /// <see cref="Image"/> is what this package knows about the release — the repository, the tag,
    /// the digest, the version the floors are judged on — and it deliberately says nothing about
    /// which registry the image is pulled from, since a mirror of the curated repository is the
    /// same release. <see cref="Reference"/> is the string the manifest actually carries, which
    /// does include the registry. Without it a registry swapped from inside an environment
    /// callback is invisible: <c>WithImageRegistry("mirror.example")</c> leaves every field of
    /// <see cref="Image"/> untouched, so the entry publishes <c>ghcr.io/...</c> while the model
    /// names the mirror and the checkpoint compares equal.
    /// </para>
    /// </remarks>
    private sealed record ManifestStructureSnapshot(
        System.Collections.Immutable.ImmutableArray<string> Mounts,
        System.Collections.Immutable.ImmutableArray<string> Endpoints,
        System.Collections.Immutable.ImmutableArray<EnvironmentCallbackAnnotation> EnvironmentCallbacks,
        System.Collections.Immutable.ImmutableArray<CommandLineArgsCallbackAnnotation> CommandLineCallbacks,
        System.Collections.Immutable.ImmutableArray<ContainerRuntimeArgsCallbackAnnotation> RuntimeCallbacks,
        string? Entrypoint,
        DocumentDBEffectiveImage Image,
        string? Reference,
        ManifestBuildSnapshot Build,
        bool ExplicitlyStarted,
        ConnectionStringSecuritySnapshot Security);

    /// <summary>
    /// The image reference the resource's manifest entry carries, composed by the same authority
    /// that composes the one Aspire writes, or <see langword="null"/> when the entry carries no
    /// image at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ManifestPublishingContext.WriteContainerAsync</c> emits <c>image</c> from
    /// <see cref="ResourceExtensions.TryGetContainerImageName(IResource, out string?)"/>, so this
    /// is literally the value that was written rather than a re-derivation of it — the
    /// <c>registry/</c> prefix, the <c>:tag</c> suffix and the <c>@sha256:</c> form a digest pin
    /// takes are all exactly as the published entry spells them. That is the whole point: the
    /// registry is a field of <see cref="ContainerImageAnnotation"/> that no other part of this
    /// snapshot records, because no rule in this package judges a release by the host it is
    /// mirrored on.
    /// </para>
    /// <para>
    /// A container build the caller owns is excluded rather than recorded, because for such a
    /// resource the reference is not what is published. The writer emits <c>build</c> and no
    /// <c>image</c> at all, and the reference
    /// <see cref="ResourceExtensions.TryGetContainerImageName(IResource, out string?)"/> would
    /// compose for it is the build's own generated
    /// <see cref="DockerfileBuildAnnotation.ImageName"/> and
    /// <see cref="DockerfileBuildAnnotation.ImageTag"/> — which
    /// <see cref="ManifestBuildSnapshot"/> already records in full, along with everything else the
    /// <c>build</c> object is written from. Recording it here as well would put a string the
    /// manifest never carries into the verdict, and would report a registry set on an annotation
    /// the entry does not publish as though the published entry had been falsified.
    /// </para>
    /// </remarks>
    private static string? CaptureManifestImageReference(IResource resource) =>
        resource.Annotations.OfType<DockerfileBuildAnnotation>().Any()
            ? null
            : resource.TryGetContainerImageName(out var reference) ? reference : null;

    /// <summary>
    /// The security state of the connection string a resource publishes, as it stood when the
    /// entry started being written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Aspire writes a resource's <c>connectionString</c> before it evaluates a single environment
    /// callback — <c>WriteContainerAsync</c> emits the type, then the connection string, then the
    /// image, and only afterwards the environment — so a callback that changes how the connection
    /// is secured changes it strictly after the string describing it has been written. That is not
    /// a hypothetical shape: <c>.WithEnvironment(_ =&gt; db.AllowInsecureTls(false))</c> is a
    /// supported call, and it publishes <c>tlsInsecure=true</c> while the final model says
    /// certificates must be valid — the manifest tells every deployment to skip certificate
    /// validation, and nothing reports it.
    /// </para>
    /// <para>
    /// All three are recorded rather than just the flags. <see cref="Tls"/> and
    /// <see cref="AllowInsecureTls"/> are the settings a caller changes;
    /// <see cref="Expression"/> is what was actually written, so a change that reaches the
    /// published string by some other route — a credential parameter, an endpoint, a database name
    /// — is caught with them.
    /// </para>
    /// <para>
    /// The expression is kept as a digest, never as itself. It carries the resource's credential
    /// parameters, and a change detected here is reported by name only, so there is no reason for
    /// this package to hold a second copy of it or to be able to put it in a message.
    /// </para>
    /// </remarks>
    private sealed record ConnectionStringSecuritySnapshot(bool Tls, bool AllowInsecureTls, string Expression);

    private static ConnectionStringSecuritySnapshot CaptureConnectionStringSecurity(
        DocumentDBServerResource server,
        IResourceWithConnectionString resource) =>
        new(server.TLS, server.AllowInsecureTls, DigestForSeal(resource.ConnectionStringExpression.ValueExpression));

    private static ManifestStructureSnapshot CaptureManifestStructure(DocumentDBServerResource resource) =>
        new(
            CaptureDataStorageMounts(resource),
            [.. resource.Annotations.OfType<EndpointAnnotation>().Select(DescribeEndpointForSeal)],
            [.. resource.Annotations.OfType<EnvironmentCallbackAnnotation>()],
            [.. resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>()],
            [.. resource.Annotations.OfType<ContainerRuntimeArgsCallbackAnnotation>()],
            resource.Entrypoint,
            ResolveEffectiveImage(resource),
            CaptureManifestImageReference(resource),
            CaptureManifestBuild(resource),
            resource.Annotations.OfType<ExplicitStartupAnnotation>().Any(),
            CaptureConnectionStringSecurity(resource, resource));

    /// <summary>
    /// The parts of an endpoint the manifest carries, and nothing else: an allocated address
    /// belongs to a run and is not written to a manifest at all.
    /// </summary>
    private static string DescribeEndpointForSeal(EndpointAnnotation endpoint) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{endpoint.Name}\u0000{endpoint.UriScheme}\u0000{endpoint.Protocol}\u0000{endpoint.Transport}\u0000{endpoint.Port}\u0000{endpoint.TargetPort}\u0000{endpoint.IsExternal}\u0000{endpoint.TargetHost}");

    /// <summary>
    /// The container build definitions a manifest entry's <c>build</c> object is written from,
    /// recorded both by instance and by value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two recordings are needed because the annotation is mutable in two different ways.
    /// <see cref="DockerfileBuildAnnotation.ContextPath"/>,
    /// <see cref="DockerfileBuildAnnotation.DockerfilePath"/>,
    /// <see cref="DockerfileBuildAnnotation.Stage"/> and
    /// <see cref="DockerfileBuildAnnotation.DockerfileFactory"/> are fixed when the annotation is
    /// constructed, so the only way to change them is to replace the annotation — which the
    /// instances catch, and which the values could not, because a factory delegate cannot be
    /// compared by value at all. Everything else — the build arguments and secrets, the image name
    /// and tag, whether the image has an entry point, the generated <c>.dockerignore</c> content —
    /// is settable on the annotation that is already there, which the instances cannot catch and
    /// the values can.
    /// </para>
    /// <para>
    /// Both matter here because Aspire writes the whole <c>build</c> object before it evaluates a
    /// single environment callback: the effective image alone cannot tell one build definition from
    /// another, since every one of them resolves to the same "this image is built from a Dockerfile
    /// the caller owns" answer.
    /// </para>
    /// </remarks>
    private sealed record ManifestBuildSnapshot(
        System.Collections.Immutable.ImmutableArray<DockerfileBuildAnnotation> Definitions,
        System.Collections.Immutable.ImmutableArray<string> Descriptions);

    private static ManifestBuildSnapshot CaptureManifestBuild(IResource resource)
    {
        System.Collections.Immutable.ImmutableArray<DockerfileBuildAnnotation> definitions =
            [.. resource.Annotations.OfType<DockerfileBuildAnnotation>()];

        return new(definitions, [.. definitions.Select(DescribeBuildForSeal)]);
    }

    /// <summary>
    /// Compares the build definitions by identity, in order. Order is compared because Aspire
    /// writes the entry from the <em>single</em> build annotation a resource carries and refuses
    /// the entry outright when there is more than one, so no legitimate reordering exists.
    /// </summary>
    private static bool SameBuildDefinitions(ManifestBuildSnapshot current, ManifestBuildSnapshot recorded)
    {
        if (current.Definitions.Length != recorded.Definitions.Length)
        {
            return false;
        }

        for (var index = 0; index < current.Definitions.Length; index++)
        {
            // Identity, not equality: two annotations can be indistinguishable by value and still
            // carry two different Dockerfile factories.
            if (!ReferenceEquals(current.Definitions[index], recorded.Definitions[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Everything a build definition contributes to the manifest, in a fixed order, with the
    /// arguments and secrets keyed rather than positional so that re-declaring them in a different
    /// order is not reported as a change.
    /// </summary>
    /// <remarks>
    /// Build arguments are described by the value Aspire itself writes into the manifest, because
    /// that is what the published artifact carries; a build secret is described by its kind and a
    /// digest instead, because the annotation may hold a literal secret and this package has no
    /// reason to keep a second copy of one. Neither ever reaches a diagnostic: the failure names
    /// the kind of change and no value at all.
    /// </remarks>
    private static string DescribeBuildForSeal(DockerfileBuildAnnotation build)
    {
        var parts = new List<string>
        {
            build.ContextPath,
            build.DockerfilePath,
            build.Stage ?? "-",
            build.ImageName ?? "-",
            build.ImageTag ?? "-",
            build.HasEntrypoint ? "entrypoint" : "build-only",
            build.BuildContextIgnoreContent is { } ignore ? "ignore=" + DigestForSeal(ignore) : "-",
        };

        foreach (var (key, value) in build.BuildArguments.OrderBy(argument => argument.Key, StringComparer.Ordinal))
        {
            parts.Add("arg=" + key + "=" + DescribeBuildValueForSeal(value));
        }

        foreach (var (key, value) in build.BuildSecrets.OrderBy(secret => secret.Key, StringComparer.Ordinal))
        {
            parts.Add("secret=" + key + "=" + DescribeBuildSecretForSeal(value));
        }

        return string.Join('\u0000', parts);
    }

    /// <summary>
    /// A build argument as the manifest writer renders it, so that a change of rendering is a
    /// change here too.
    /// </summary>
    private static string DescribeBuildValueForSeal(object? value) =>
        value switch
        {
            null => "null",
            string text => "s:" + text,
            IManifestExpressionProvider expression => "x:" + expression.ValueExpression,
            bool flag => flag ? "b:true" : "b:false",
            _ => "o:" + value.ToString(),
        };

    /// <summary>
    /// A build secret by kind and digest. A file secret is described by its path, which is what the
    /// manifest carries for it and is not itself the secret.
    /// </summary>
    private static string DescribeBuildSecretForSeal(object? value) =>
        value switch
        {
            FileInfo file => "file:" + file.FullName,
            null => "env:null",
            _ => "env:" + DigestForSeal(DescribeBuildValueForSeal(value)),
        };

    /// <summary>
    /// A one-way digest, so a value can be compared with itself later without being retained.
    /// </summary>
    private static string DigestForSeal(string value) =>
        Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// Fails the publish when the model changed while the resource's manifest entry was being
    /// written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing is repaired and the entry is not rewritten. Part of it is already in the writer by
    /// the time the mutation is observable, and the fields that were written cannot be taken back;
    /// what can be guaranteed is that the operation fails, which is what the publishing pipeline
    /// reports and what makes <c>aspire publish</c> exit non-zero without leaving a usable
    /// manifest behind.
    /// </para>
    /// <para>
    /// No value is reported, only what kind of thing changed: the callback that changed the model
    /// may well be the one carrying a secret.
    /// </para>
    /// </remarks>
    private static void VerifyManifestStructureUnchanged(
        DocumentDBServerResource resource,
        ManifestStructureSnapshot before)
    {
        var after = CaptureManifestStructure(resource);

        var change =
            !after.Mounts.SequenceEqual(before.Mounts, StringComparer.Ordinal)
                ? "a volume or bind mount was added, removed or changed"
            : !after.Endpoints.SequenceEqual(before.Endpoints, StringComparer.Ordinal)
                ? "an endpoint was added, removed, reordered or re-pointed"
            : !SameCallbacks(after.EnvironmentCallbacks, before.EnvironmentCallbacks)
                ? "an environment callback was added or removed"
            : !SameCallbacks(after.CommandLineCallbacks, before.CommandLineCallbacks)
                ? "a command-line callback was added or removed"
            : !SameCallbacks(after.RuntimeCallbacks, before.RuntimeCallbacks)
                ? "a container-runtime-argument callback was added or removed"
            : !string.Equals(after.Entrypoint, before.Entrypoint, StringComparison.Ordinal)
                ? "its container entrypoint changed"
            : !after.Image.Equals(before.Image)
                ? "the image it will run changed"
            : !string.Equals(after.Reference, before.Reference, StringComparison.Ordinal)
                ? "the exact image reference it publishes changed — the registry it is pulled from, or some other part of the reference that names no different release"
            : !SameBuildDefinitions(after.Build, before.Build)
                ? "the container build definition it publishes was added, removed or replaced"
            : !after.Build.Descriptions.SequenceEqual(before.Build.Descriptions, StringComparer.Ordinal)
                ? "the container build definition it publishes changed"
            : after.ExplicitlyStarted != before.ExplicitlyStarted
                ? "its explicit-start setting changed"
            : after.Security.Tls != before.Security.Tls
                ? "whether its published connection string uses TLS changed"
            : after.Security.AllowInsecureTls != before.Security.AllowInsecureTls
                ? "whether its published connection string accepts an invalid TLS certificate changed"
            : !string.Equals(after.Security.Expression, before.Security.Expression, StringComparison.Ordinal)
                ? "the connection string it publishes changed"
            : null;

        if (change is null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' was changed while its manifest entry was being " +
            $"written: {change}. Aspire writes a container's connection string, image, entrypoint " +
            $"and mounts before it evaluates the environment callbacks and its bindings after them, " +
            $"so a change made from inside that evaluation lands in the model but not in the fields " +
            $"that have already been written: the published entry would describe a resource neither " +
            $"the model nor the data-storage rules ever judged, and a TLS setting changed that way " +
            $"is published inverted — every deployment reading the manifest would secure the " +
            $"connection the way it was before the change. The publish is failed and the partly " +
            $"written manifest is abandoned rather than completed. Recovery: configure the resource " +
            $"while the application model is being built (WithDataVolume(), WithDataBindMount(...), " +
            $"WithEndpoint(...), WithImage(...), WithImageTag(...), WithImageRegistry(...), " +
            $"UseTls(...), AllowInsecureTls(...)) instead of " +
            $"mutating it from a WithEnvironment(...) callback.");
    }

    /// <summary>
    /// Fails the resource when anything the storage verdict rests on changed after the verdict was
    /// recorded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called from <see cref="VerifyTerminalConfigurationSeal"/>, and so from the two checkpoints
    /// Aspire never caches: the container-runtime-arguments callback, which a run re-invokes on
    /// every container creation after the last opportunity a caller has to change anything, and
    /// the manifest publishing callback, which the publishing pipeline restores after every model
    /// event and Aspire runs while it serializes the resource.
    /// </para>
    /// <para>
    /// Nothing is repaired and nothing is re-judged. Re-running the rules is not an option: Aspire
    /// would keep the recorded environment anyway, so a second verdict would describe a container
    /// that is not the one being created. Starting or publishing on a verdict that has since been
    /// contradicted is the failure this exists to prevent.
    /// </para>
    /// <para>
    /// No value is reported, only what kind of thing changed: the callback that changed the model
    /// may well be the one carrying a secret.
    /// </para>
    /// </remarks>
    private static void VerifyDataStorageSeal(DocumentDBServerResource resource)
    {
        if (resource.Annotations.OfType<DataStorageGuardAnnotation>().LastOrDefault() is not { } guard ||
            guard.Seal is not { } seal)
        {
            return;
        }

        // Membership catches a pipeline that grew or shrank; being last catches one whose existing
        // callbacks were reordered around the guard, which changes the last writer just as surely.
        // The command-line pipeline gets the same treatment from the terminal guard.
        EnsureGuardRunsLast(resource, guard.Environment, "environment");

        var current = CaptureDataStorageSeal(resource, seal.DataPath);

        if (!current.Mounts.SequenceEqual(seal.Mounts, StringComparer.Ordinal))
        {
            throw StaleDataStorageConfiguration(resource, seal, "a volume or bind mount was added, removed or changed");
        }

        if (!SameCallbacks(current.EnvironmentCallbacks, seal.EnvironmentCallbacks))
        {
            throw StaleDataStorageConfiguration(
                resource, seal, $"an environment callback was added or removed, so {DataPathEnvVarName} is no longer known to be the value that was judged");
        }

        if (!SameCallbacks(current.CommandLineCallbacks, seal.CommandLineCallbacks))
        {
            throw StaleDataStorageConfiguration(
                resource, seal, "a command-line callback was added or removed, so the reserved data-path arguments were not all scanned");
        }

        if (!SameCallbacks(current.RuntimeCallbacks, seal.RuntimeCallbacks))
        {
            throw StaleDataStorageConfiguration(
                resource, seal, "a container-runtime-argument callback was added or removed, and those run after this check and before the container's environment is gathered");
        }

        if (current.ExplicitlyStarted != seal.ExplicitlyStarted)
        {
            throw StaleDataStorageConfiguration(
                resource, seal, "its explicit-start setting changed, which is what decides whether sharing a data directory is a warning or a failure");
        }

        if (!current.Image.Equals(seal.Image))
        {
            throw StaleDataStorageConfiguration(
                resource, seal, "the image it will run changed, and whether the data directory is interlocked is a property of the release");
        }
    }

    private static InvalidOperationException StaleDataStorageConfiguration(
        DocumentDBServerResource resource,
        DataStorageSeal seal,
        string change)
    {
        var judged = seal.DataPath is { } dataPath
            ? $"its data directory ('{dataPath}')"
            : "its storage (it mounted none)";

        return new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' was changed after {judged} had already been " +
            $"checked: {change}. Aspire records each callback's result the first time it runs and " +
            $"reuses it for the rest of the run, so the storage rules cannot be applied again to " +
            $"the configuration the container or the manifest would actually receive. This usually " +
            $"comes from building the resource's configuration early — ExecutionConfigurationBuilder " +
            $"from an IDistributedApplicationLifecycleHook or an event subscriber — and then " +
            $"changing the resource. The resource is failed instead of being started or published " +
            $"on an unchecked data directory: a read-only mount there stops DocumentDB from taking " +
            $"ownership of it, and a shared one puts two clusters on one directory. Recovery: " +
            $"finish configuring the resource before anything reads its configuration, or make the " +
            $"change part of the application model (WithDataVolume(), WithDataBindMount(...), " +
            $"WithEnvironment(\"{DataPathEnvVarName}\", ...)) while it is being built.");
    }

    /// <summary>
    /// A logger for the guard's advisory warnings.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Not <see cref="EnvironmentCallbackContext.Logger"/>: Aspire discovers a container's
    /// dependencies before it builds its configuration, and that pass runs the environment
    /// callbacks — through the same one-shot cache — with no logger attached. The guard's callback
    /// is therefore evaluated once, usually by that pass, and anything written to the context's
    /// logger is discarded. The AppHost's own services are captured when the guard is installed so
    /// there is a logger to write to whichever pass gets there first.
    /// </para>
    /// <para>
    /// The destination is the AppHost's log, under
    /// <see cref="StorageLoggerCategory"/>, rather than the resource's log pane. These warnings are
    /// about how the resource was configured and are produced before the container exists, so they
    /// belong with the orchestration diagnostics; the resource pane carries the container's own
    /// output, whose stream is not yet being replayed when the configuration is built.
    /// </para>
    /// </remarks>
    private static ILogger? TryGetStorageLogger(
        DocumentDBServerResource resource,
        EnvironmentCallbackContext context)
    {
        var services = resource.Annotations.OfType<DataStorageGuardAnnotation>().LastOrDefault()?.Services
            ?? TryGetExecutionServices(context.ExecutionContext);

        return services?.GetService<ILoggerFactory>()?.CreateLogger(StorageLoggerCategory)
            ?? context.Logger;
    }

    /// <summary>
    /// The AppHost's services when the execution context carries them, and <see langword="null"/>
    /// when it does not.
    /// </summary>
    /// <remarks>
    /// <see cref="DistributedApplicationExecutionContext.Services"/> is documented to throw when
    /// the context was built without a service provider, which is what a context constructed by
    /// hand — the discovery pass, a test harness, a caller reading the configuration itself — looks
    /// like. Not having somewhere to write an advisory warning is not a reason to fail a resource,
    /// so the absence is treated as an absence and the callback's own logger is used instead.
    /// </remarks>
    private static IServiceProvider? TryGetExecutionServices(DistributedApplicationExecutionContext executionContext)
    {
        try
        {
            return executionContext.Services;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Refuses a mount target whose <c>..</c> segments reach above the container root. Docker does
    /// not refuse one: it clamps the target and mounts on the clamped path, so <c>/../data</c>
    /// becomes <c>/data</c> and the caller's storage lands on a directory they did not name. That
    /// is unsafe in both directions — an unrelated mount can take over the data directory, and a
    /// mount meant for the data directory can collide with another — so the spelling is refused
    /// before the container is created.
    /// </summary>
    private static void RejectMountTargetsThatEscapeContainerRoot(IResource resource)
    {
        foreach (var mount in resource.Annotations.OfType<ContainerMountAnnotation>())
        {
            if (ClassifyContainerPath(mount.Target, out var canonical) != ContainerPathProblem.EscapesRoot)
            {
                continue;
            }

            var description = mount.Type == ContainerMountType.BindMount
                ? $"bind mount of '{mount.Source}'"
                : mount.Source is null ? "anonymous volume" : $"volume '{mount.Source}'";

            throw new InvalidOperationException(
                $"DocumentDB resource '{resource.Name}' mounts a {description} at '{mount.Target}', " +
                $"which reaches above the container root. The container runtime does not refuse " +
                $"that spelling — it clamps the target and mounts on '{canonical}' instead, so the " +
                $"storage lands on a directory the call never named and can silently become, or " +
                $"collide with, the DocumentDB data directory. Recovery: write the resolved target " +
                $"('{canonical}') if that is what was meant, or correct the path.");
        }
    }

    /// <summary>
    /// The container path DocumentDB will really write to on this run, canonicalized and written
    /// back into the environment so the container consumes exactly the value that was judged.
    /// Returns <see langword="null"/> when the value cannot be a path on this run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>DATA_PATH</c> is an ordinary environment variable, so the value that reaches the
    /// container is whatever the environment callbacks leave behind — the storage helpers' writes,
    /// a raw <c>WithEnvironment("DATA_PATH", ...)</c>, or a callback that computes one — with the
    /// last writer winning. This runs as the last callback in that same pipeline, so it reads the
    /// final value rather than re-running anything.
    /// </para>
    /// <para>
    /// A deferred value (a parameter, a reference expression) is resolved once, here, with the
    /// context Aspire itself builds for an environment variable, and the canonical result replaces
    /// it. Aspire then has a string to render and never asks the provider again, so there is
    /// exactly one evaluation and no way for the guard and the container to see different values.
    /// </para>
    /// <para>
    /// In publish mode a deferred value cannot be resolved: it is a manifest expression, and
    /// reading the value behind it would both fail (the value belongs to the deployment, not the
    /// build) and put a secret into a place it does not belong. Such a value is therefore refused
    /// whenever the resource also mounts storage, because then the read-only, duplicate-mount and
    /// shared-data-directory rules would all be answering about a directory nobody can name. A
    /// resource that mounts nothing has no storage to get wrong, so there the deferred value is
    /// left alone.
    /// </para>
    /// <para>
    /// Nothing else is read or resolved: the password and every other environment value are left
    /// exactly as the callbacks produced them.
    /// </para>
    /// <para>
    /// An absent, null or empty <c>DATA_PATH</c> is the image's own default. The entrypoint
    /// applies <c>DATA_PATH=${DATA_PATH:-/data}</c>, which treats empty and unset alike, so an
    /// empty value is judged as <c>/data</c> rather than turned into a failure of this package's
    /// invention — and the canonical <c>/data</c> is then written into the environment, so a custom
    /// image whose own default is somewhere else cannot quietly write to a directory the guard
    /// never looked at.
    /// </para>
    /// </remarks>
    private static async ValueTask<string?> CanonicalizeEffectiveDataPathAsync(
        IResource resource,
        EnvironmentCallbackContext context)
    {
        if (!context.EnvironmentVariables.TryGetValue(DataPathEnvVarName, out var value) || value is null)
        {
            // Written rather than assumed: the checks below are about '/data', so '/data' is what
            // the container must be told to use, whatever its image would have defaulted to.
            context.EnvironmentVariables[DataPathEnvVarName] = DefaultMountedDataPath;
            return DefaultMountedDataPath;
        }

        string? dataPath;
        if (value is string literal)
        {
            dataPath = literal;
        }
        else if (context.ExecutionContext.IsPublishMode)
        {
            if (resource.Annotations.OfType<ContainerMountAnnotation>().Any())
            {
                throw new InvalidOperationException(
                    $"DocumentDB resource '{resource.Name}' sets {DataPathEnvVarName} to a value that " +
                    $"is only known at deployment time, and also mounts storage. In publish mode the " +
                    $"value is a manifest expression, so the data directory cannot be identified: the " +
                    $"read-only, duplicate-mount and shared-data-directory rules would all be silently " +
                    $"skipped, and a manifest that puts two DocumentDB resources on one data directory " +
                    $"would be published without complaint. Resolving it here is not an option either " +
                    $"— the value belongs to the deployment, and a parameter may be a secret. " +
                    $"Recovery: give {DataPathEnvVarName} a literal path (or leave it to " +
                    $"WithDataVolume()/WithDataBindMount(...), which mount the container default " +
                    $"'{DefaultMountedDataPath}'), and use a parameter for the storage source instead " +
                    $"of the container path.");
            }

            // No mounts, so there is no storage this value could be wrong about.
            return null;
        }
        else if (value is IValueProvider provider)
        {
            // The same context Aspire's own environment resolution passes: the resource asking for
            // the value, in this AppHost invocation.
            dataPath = await provider.GetValueAsync(
                new ValueProviderContext { ExecutionContext = context.ExecutionContext, Caller = resource },
                context.CancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Matches how Aspire renders a value that is neither a string nor a value provider.
            dataPath = value.ToString();
        }

        if (string.IsNullOrEmpty(dataPath))
        {
            // Null is dropped by Aspire and empty is the image's own default; both mean '/data'.
            // The canonical string is written back so the dashboard and the container agree.
            context.EnvironmentVariables[DataPathEnvVarName] = DefaultMountedDataPath;
            return DefaultMountedDataPath;
        }

        var canonical = ClassifyContainerPath(dataPath, out var resolved) switch
        {
            ContainerPathProblem.None => resolved,

            ContainerPathProblem.NotAbsolute => throw new InvalidOperationException(
                InvalidDataPathMessage(
                    resource,
                    dataPath,
                    "is not an absolute path inside the container (it does not start with '/')")),

            ContainerPathProblem.EscapesRoot => throw new InvalidOperationException(
                InvalidDataPathMessage(
                    resource,
                    dataPath,
                    $"reaches above the container root. There is nothing above '/', so the path " +
                    $"silently becomes '{resolved}' — and a mount written the same way is clamped " +
                    $"the same way, which is how storage ends up somewhere nobody named")),

            _ => throw new InvalidOperationException(
                InvalidDataPathMessage(
                    resource,
                    dataPath,
                    "resolves to the container root '/': the runtime collapses '.' and '..' " +
                    "segments before mounting, so an alias such as '/data/..' is the root itself, " +
                    "which cannot hold a PostgreSQL cluster")),
        };

        context.EnvironmentVariables[DataPathEnvVarName] = canonical;
        return canonical;
    }

    /// <summary>
    /// The mount that really supplies the data directory, and the container path it lands on.
    /// </summary>
    /// <remarks>
    /// A mount does not have to be <em>on</em> <c>DATA_PATH</c> to back it: a volume mounted at
    /// <c>/data</c> also supplies <c>/data/cluster</c>. The most specific mount wins, exactly as
    /// the kernel resolves it, so a mount on <c>/data/cluster</c> takes precedence over one on
    /// <c>/data</c>. Matching is on segment boundaries, so <c>/database</c> does not back
    /// <c>/data</c>.
    /// </remarks>
    private static (string? Target, List<ContainerMountAnnotation> Mounts) SelectBackingMount(
        IResource resource,
        string canonicalDataPath)
    {
        string? bestTarget = null;
        var mounts = new List<ContainerMountAnnotation>();

        foreach (var mount in resource.Annotations.OfType<ContainerMountAnnotation>())
        {
            if (ResolveMountTarget(mount) is not { } target || !BacksContainerPath(target, canonicalDataPath))
            {
                continue;
            }

            if (bestTarget is null || target.Length > bestTarget.Length)
            {
                bestTarget = target;
                mounts.Clear();
                mounts.Add(mount);
            }
            else if (string.Equals(target, bestTarget, StringComparison.Ordinal))
            {
                mounts.Add(mount);
            }
        }

        return (bestTarget, mounts);
    }

    private static string ReadOnlyDataStorageMessage(
        IResource resource,
        string dataPath,
        string mountTarget,
        ContainerMountAnnotation mount)
    {
        var backing = string.Equals(mountTarget, dataPath, StringComparison.Ordinal)
            ? $"its data directory ('{dataPath}')"
            : $"'{mountTarget}', the directory that backs its data directory ('{dataPath}')";

        var source = mount.Type == ContainerMountType.BindMount
            ? $"'{mount.Source}'"
            : mount.Source is null ? "the anonymous volume" : $"volume '{mount.Source}'";

        return
            $"DocumentDB resource '{resource.Name}' mounts {backing} read-only. DocumentDB requires " +
            $"a writable data directory: the container entrypoint takes ownership of it and " +
            $"PostgreSQL initialises and writes WAL there. DocumentDB 1.0.0 would stop at once with a " +
            $"'Read-only file system' error; older images run for about a minute and " +
            $"then fail with the misleading banner 'PostgreSQL failed to start within 60 seconds', " +
            $"hiding the real cause ('initdb: error: could not change permissions of directory " +
            $"\"{dataPath}\": Read-only file system'). Recovery: mount {source} writable, " +
            $"or use WithDataVolume()/WithDataBindMount(...), which reject read-only data storage " +
            $"up front.";
    }

    /// <summary>
    /// Registers the host storage this resource's data directory occupies and fails — or warns —
    /// when another DocumentDB resource has already registered the same one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each resource registers while its own configuration pipeline runs, so no peer's callbacks
    /// are ever executed on its behalf and no unrelated value is resolved. Every peer already
    /// registered on the same storage is examined before anything is reported: a pairing that only
    /// warrants a warning must not mask a later peer that warrants a failure, and which resource
    /// reaches the storage first must not change the verdict.
    /// </para>
    /// <para>
    /// What is registered is the directory the cluster really occupies, not the pair of strings it
    /// was spelled with. For a bind mount that is one host path — the mount source with the part of
    /// <c>DATA_PATH</c> that falls below the mount target appended — so a resource that binds
    /// <c>/srv/documentdb</c> and writes to <c>/data/cluster</c> and a resource that binds
    /// <c>/srv/documentdb/cluster</c> and writes to <c>/data</c> are recognised as the one
    /// directory they are. It is compared with the host's own case rules, which is also what makes
    /// <c>/data/Cluster</c> and <c>/data/cluster</c> one directory on a case-insensitive host and
    /// two on Linux.
    /// </para>
    /// <para>
    /// A volume name is not a path and cannot be combined with one, so a volume's identity stays
    /// its name plus the subdirectory, compared exactly: the container reads that subdirectory on
    /// its own case-sensitive filesystem.
    /// </para>
    /// </remarks>
    private static void ClaimDataStorage(
        DataStorageCoordinator coordinator,
        DocumentDBServerResource resource,
        ContainerMountAnnotation dataMount,
        string mountTarget,
        string dataPath,
        EnvironmentCallbackContext context,
        ref int sharedStorageWarningLogged)
    {
        // Two resources contend only when their data directories are the same directory: one
        // volume shared as '/data/alpha' and '/data/beta' is two directories, not one cluster.
        var subpath = dataPath.Length == mountTarget.Length
            ? string.Empty
            : dataPath[(mountTarget.Length + 1)..];

        string key;
        string description;

        if (dataMount.Type == ContainerMountType.BindMount)
        {
            var hostDirectory = CanonicalizeHostDataDirectory(dataMount.Source!, subpath);
            description = $"host directory '{hostDirectory}'";

            key = "bind\u0000" + (HostPathComparison == StringComparison.Ordinal
                ? hostDirectory
                : hostDirectory.ToUpperInvariant());
        }
        else
        {
            description = $"volume '{dataMount.Source}'";
            if (subpath.Length > 0)
            {
                description += $" (subdirectory '{subpath}')";
            }

            key = $"volume\u0000{dataMount.Source}\u0000{subpath}";
        }

        var peers = coordinator.Register(key, resource);
        if (peers.Count == 0)
        {
            return;
        }

        var thisInterlocked = ResolvesToDataVolumeAwareImage(resource);
        var thisExplicitlyStarted = resource.Annotations.OfType<ExplicitStartupAnnotation>().Any();
        List<string>? warnings = null;

        foreach (var other in peers)
        {
            // The refusal is a feature of the image, not of Aspire: only a pair that both hold the
            // lock can be trusted to fail loudly instead of corrupting the cluster, so only such a
            // pair is eligible for the warning downgrade.
            var bothInterlocked = thisInterlocked && ResolvesToDataVolumeAwareImage(other);
            var explicitlyStarted =
                thisExplicitlyStarted || other.Annotations.OfType<ExplicitStartupAnnotation>().Any();

            if (bothInterlocked && explicitlyStarted)
            {
                (warnings ??= []).Add(SharedDataDirectoryMessage(
                    resource, other, description, interlocked: true, explicitStartNote: true));
                continue;
            }

            throw new InvalidOperationException(
                SharedDataDirectoryMessage(resource, other, description, bothInterlocked, explicitStartNote: false));
        }

        if (warnings is not null && Interlocked.CompareExchange(ref sharedStorageWarningLogged, 1, 0) == 0)
        {
            var logger = TryGetStorageLogger(resource, context);
            foreach (var warning in warnings)
            {
                logger?.LogWarning("{Message}", warning);
            }
        }
    }

    /// <summary>
    /// From 1.3.0 the Local entrypoint refuses a password file alongside the password supplied
    /// by AddDocumentDB. Report the conflict without resolving or logging the file path.
    /// </summary>
    private static void RejectConflictingPasswordFile(IResource resource)
    {
        if (ResolveEffectiveImage(resource).KnownVersion is { } version && version >= FirstPasswordFileVersion)
        {
            throw new InvalidOperationException(
                $"DocumentDB resource '{resource.Name}' cannot use {PasswordFileEnvVarName} or " +
                $"'--password-file' because AddDocumentDB supplies {PasswordEnvVarName}. " +
                "Remove the file setting and pass a secret password parameter to AddDocumentDB.");
        }
    }

    /// <summary>
    /// Refuses <c>-d</c> and <c>--data-path</c> overrides and conflicting <c>--password-file</c>
    /// options in the container entrypoint arguments.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The image's <c>--data-path</c> overrides <c>DATA_PATH</c> after this guard has checked it.
    /// Reserve <c>-d</c> as well in case a future image accepts that short form.
    /// </para>
    /// <para>
    /// The argument is refused rather than honoured. Following it would mean resolving the
    /// argument pipeline as well, and the same value can only be trusted if it is resolved exactly
    /// once; the environment variable already has a single, checked path through this guard, so
    /// there is nothing to gain by adding a second.
    /// </para>
    /// <para>
    /// A token that is not a literal string cannot be read without resolving it, and resolving it
    /// here would be a second evaluation of a value Aspire is about to evaluate itself — of a
    /// parameter whose sensitivity would be lost if the resolved string were written back, at that.
    /// So such a token is refused unless its position makes it impossible for it to be an option at
    /// all: the entrypoint's own grammar is <c>--option value</c>, so a token that directly follows
    /// a literal option known to take a value is that option's operand and is left alone. Anywhere
    /// else it could resolve to <c>--data-path</c>, and the resource is failed instead.
    /// </para>
    /// </remarks>
    private static void RejectReservedEntrypointArguments(IResource resource, IEnumerable<object> arguments)
    {
        // Through 1.2.0 '--username --owner X' consumes '--owner' as the value and reads 'X'
        // as an option name. From 1.3.0 the image rejects the missing value before reaching 'X'.
        // Track literal operands too so the guard covers both cases.
        var expectOperand = false;

        foreach (var argument in arguments)
        {
            if (expectOperand)
            {
                expectOperand = false;
                continue;
            }

            if (argument is not string text)
            {
                throw new InvalidOperationException(
                    $"DocumentDB resource '{resource.Name}' passes a command-line argument whose value " +
                    $"is only known later (a parameter or an expression) in a position where the " +
                    $"container entrypoint reads an option name. The entrypoint treats " +
                    $"'--data-path' as an override of the {DataPathEnvVarName} environment variable, " +
                    $"so a token that resolved to it there would move the data directory past the " +
                    $"read-only, duplicate-mount and shared-data-directory checks — and the guard " +
                    $"cannot rule that out without resolving the token a second time, which would " +
                    $"both duplicate Aspire's own evaluation and risk exposing a secret. Recovery: " +
                    $"pass option names as literal strings (a deferred value is fine as the operand " +
                    $"of one, as in WithArgs(\"--log-level\", level)), and set the data directory " +
                    $"through storage — WithDataVolume(), WithDataBindMount(...), or " +
                    $"WithEnvironment(\"{DataPathEnvVarName}\", ...).");
            }

            var name = text;
            var separator = text.IndexOf('=', StringComparison.Ordinal);
            if (separator >= 0)
            {
                name = text[..separator];
            }

            if (string.Equals(name, "--password-file", StringComparison.Ordinal))
            {
                RejectConflictingPasswordFile(resource);
            }

            if (string.Equals(name, "--data-path", StringComparison.Ordinal) ||
                string.Equals(name, "-d", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"DocumentDB resource '{resource.Name}' passes the command-line argument '{text}'. " +
                    $"The container entrypoint treats '--data-path' as an override of the DATA_PATH " +
                    $"environment variable ('-d' is reserved for the same setting), so it would move " +
                    $"the data directory to a path the environment never names — past the read-only, " +
                    $"duplicate-mount and shared-data-directory checks, and past the mount that was " +
                    $"supposed to back it. Recovery: set the data directory through storage instead — " +
                    $"WithDataVolume(), WithDataBindMount(...), or WithEnvironment(\"{DataPathEnvVarName}\", ...) " +
                    $"— and remove the argument.");
            }

            // A joined '--option=value' cannot consume the next token. The 1.3.0 entrypoint
            // rejects the joined spelling and requires a separate value.
            expectOperand = separator < 0 && s_valueTakingEntrypointOptions.Contains(name);
        }
    }

    /// <summary>
    /// The environment variables whose value this package decides, and which therefore may not be
    /// set from outside the model.
    /// </summary>
    /// <remarks>
    /// <c>DATA_PATH</c> is the storage guard's own: the whole read-only, duplicate-mount and
    /// shared-directory verdict is a statement about the one path it canonicalized, so a second
    /// channel to that value would move the data directory past every rule. The credentials are
    /// here because they are what the connection string this package generates authenticates with,
    /// so replacing one of them leaves the container and every consumer of the resource
    /// disagreeing about how to log in — and because a raw <c>--env</c> is where a password would
    /// be written in the clear. <c>PASSWORD_FILE</c> conflicts with the supplied <c>PASSWORD</c>
    /// on the 1.3.0 image.
    /// </remarks>
    private static readonly string[] s_guardOwnedEnvironmentVariables =
    [
        DataPathEnvVarName,
        UserEnvVarName,
        PasswordEnvVarName,
        PasswordFileEnvVarName,
    ];

    /// <summary>
    /// The environment variables the OpenTelemetry compatibility wrapper's own command depends on.
    /// They are added to <see cref="s_guardOwnedEnvironmentVariables"/> only while the wrapper is
    /// required, because outside that case this package has made no promise about them.
    /// </summary>
    private static readonly string[] s_openTelemetryRuntimeProtectedEnvironmentVariables =
    [
        "CONFIG_DIR",
        "GATEWAY_HOME",
        DataPathEnvVarName,
        EnableTelemetryEnvVarName,
        OtelMetricsEnabledEnvVarName,
        OtelExporterOtlpMetricsEndpointEnvVarName,
        OtelExporterOtlpMetricsTimeoutEnvVarName,
        OtelMetricExportIntervalEnvVarName,
        OtelServiceNameEnvVarName,
        OtelServiceVersionEnvVarName,
        "OTEL_EXPORTER_OTLP_ENDPOINT",
        "OTEL_EXPORTER_OTLP_TIMEOUT",
        "OTEL_RESOURCE_ATTRIBUTES",
    ];

    /// <summary>
    /// Reads the finished container-runtime argument list once, with the container runtime's own
    /// option grammar, and fails the resource when it carries an option that would add storage, set
    /// an environment variable this package owns, replace the entry point, or displace the image.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ContainerResourceBuilderExtensions.WithContainerRuntimeArgs{T}(IResourceBuilder{T}, string[])"/>
    /// hands its arguments to <c>docker run</c> or <c>podman run</c> ahead of the image, so they
    /// are not part of the model: <c>--mount</c>, <c>-v</c>, <c>--volume</c>,
    /// <c>--volumes-from</c>, <c>--tmpfs</c>, <c>--volume-driver</c>, <c>--storage-opt</c>,
    /// <c>--chrootdirs</c>, <c>--ipc</c>, <c>--pod</c>, <c>--pod-id-file</c>,
    /// <c>--read-only-tmpfs</c>, <c>--systemd</c>, <c>--use-api-socket</c> and Podman's
    /// <c>--secret</c>, <c>--image-volume</c> and <c>--init-path</c> add, select or alter storage
    /// with no <see cref="ContainerMountAnnotation"/> to read, <c>--read-only</c> makes the data
    /// directory unwritable without one either, <c>--env</c> sets <c>DATA_PATH</c> without an
    /// <see cref="EnvironmentCallbackAnnotation"/> — as do Podman's <c>--env-host</c>,
    /// <c>--env-merge</c>, <c>--unsetenv</c> and <c>--unsetenv-all</c> — <c>--entrypoint</c>
    /// replaces the entry point without touching <see cref="ContainerResource.Entrypoint"/>, and
    /// Podman's <c>--rootfs</c> replaces the image with a directory. Every storage rule in this
    /// package is written against the model, so each of those reaches past all of them: a
    /// read-only mount added this way starts a container DocumentDB cannot initialise, and a shared
    /// one puts two clusters on one directory, with nothing reported either time.
    /// </para>
    /// <para>
    /// Read here rather than where the arguments are written, because only the last
    /// container-runtime-argument callback sees the whole line — earlier callbacks append to the
    /// same list, and a value a callback contributed is not visible from the call that registered
    /// it. <see cref="EnsureTerminalCallbackRunsLast{TAnnotation}"/> is what makes this callback
    /// that one, and there is one such callback for the package, so the storage rules and the
    /// OpenTelemetry wrapper judge the same line rather than competing for the last position.
    /// </para>
    /// <para>
    /// While the wrapper is required the list is resolved first and written back, so the exact
    /// strings validated here are the exact strings the runtime receives and Aspire does not
    /// evaluate a deferred value a second time. Otherwise nothing is resolved: a deferred token
    /// where the runtime reads an option name could be any of the refused options and is reported
    /// as such, which is the fail-closed answer that does not duplicate Aspire's own evaluation of
    /// a value that may be a secret.
    /// </para>
    /// <para>
    /// The reading is the container runtime's own grammar rather than a search for dangerous
    /// spellings; see <see cref="DocumentDBContainerRuntimeArguments"/>. A search would refuse
    /// <c>--label -v</c>, which passes a label, and accept <c>--mount=type=bind,...</c>, which
    /// mounts. Ordinary arguments — <c>--cap-add</c>, <c>--network</c>, <c>--memory</c>,
    /// <c>--pull</c>, <c>--platform</c>, <c>--dns</c>, and the Podman-only <c>--tz</c>,
    /// <c>--sdnotify</c>, <c>--uidmap</c> — are passed through untouched. While the wrapper owns
    /// the command the reading is stricter in one respect only: an option neither runtime
    /// documents is refused rather than read as a flag, because an option nothing here models
    /// could consume the token after it and that token is the wrapper's own command.
    /// </para>
    /// <para>
    /// No value the caller wrote ever reaches a message, whether it is a literal, a parameter
    /// resolved later, or the error a resolution raised. What is reported is the option spelling
    /// the parser's own table holds and, for an environment option, the package-owned variable name
    /// this package itself chose; an operand is never reported at all, and neither is a positional
    /// token — a positional is where a caller would have written a connection string.
    /// </para>
    /// </remarks>
    private static async Task ValidateContainerRuntimeArgumentsAsync(
        DocumentDBServerResource resource,
        ContainerRuntimeArgsCallbackContext context,
        DistributedApplicationExecutionContext executionContext)
    {
        var wrapperRequired =
            ResolveOpenTelemetryGatewayConfigurationRequirement(resource) ==
                GatewayConfigurationRequirement.Required;

        // Two authorities, one reading. The storage guard owns DATA_PATH and the credentials and
        // is answerable for every resource; the OpenTelemetry wrapper additionally owns the
        // container's whole command while it is required. They differ in which variables they
        // claim and in how strictly they read an option neither runtime documents — nothing else.
        var resolved = wrapperRequired
            ? await ResolveContainerRuntimeArgumentsAsync(resource, context, executionContext).ConfigureAwait(false)
            : null;

        var finding = DocumentDBContainerRuntimeArguments.Read(
            resolved ?? [.. context.Args],
            wrapperRequired
                ? ResolveOpenTelemetryProtectedEnvironmentVariable
                : ResolveGuardOwnedEnvironmentVariable,
            wrapperRequired
                ? DocumentDBRuntimeArgumentStrictness.Strict
                : DocumentDBRuntimeArgumentStrictness.Grammar);

        if (finding.Verdict != DocumentDBRuntimeArgumentVerdict.Harmless)
        {
            throw wrapperRequired
                ? DescribeUnsafeOpenTelemetryRuntimeArgument(resource, finding)
                : DescribeUnsafeRuntimeArgument(resource, finding);
        }

        if (resolved is null)
        {
            return;
        }

        // Hand the runtime the very strings that were validated, so a deferred value is neither
        // resolved twice nor able to resolve to something else on the second reading.
        context.Args.Clear();
        foreach (var argument in resolved)
        {
            context.Args.Add(argument);
        }
    }

    /// <summary>
    /// This package's own spelling of a guard-owned environment variable, or <see langword="null"/>
    /// when the name or prefix does not match one.
    /// </summary>
    /// <remarks>
    /// The name that comes back is the one held in
    /// <see cref="s_guardOwnedEnvironmentVariables"/>, never the caller's token, which is what lets
    /// a diagnostic name the variable without naming anything that was read.
    /// </remarks>
    private static string? ResolveGuardOwnedEnvironmentVariable(
        string value,
        DocumentDBEnvironmentVariableMatch match) =>
        ResolveOwnedEnvironmentVariable(s_guardOwnedEnvironmentVariables, value, match);

    /// <summary>
    /// The same for the OpenTelemetry wrapper, which owns everything the storage guard owns and,
    /// while it is required, the variables its own command depends on as well.
    /// </summary>
    private static string? ResolveOpenTelemetryProtectedEnvironmentVariable(
        string value,
        DocumentDBEnvironmentVariableMatch match) =>
        ResolveGuardOwnedEnvironmentVariable(value, match)
            ?? ResolveOwnedEnvironmentVariable(
                s_openTelemetryRuntimeProtectedEnvironmentVariables,
                value,
                match);

    private static string? ResolveOwnedEnvironmentVariable(
        IReadOnlyList<string> ownedVariables,
        string value,
        DocumentDBEnvironmentVariableMatch match)
    {
        foreach (var owned in ownedVariables)
        {
            if ((match == DocumentDBEnvironmentVariableMatch.Exact &&
                 string.Equals(owned, value, StringComparison.Ordinal)) ||
                (match == DocumentDBEnvironmentVariableMatch.Prefix &&
                 owned.StartsWith(value, StringComparison.Ordinal)))
            {
                return owned;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the completed runtime-argument list exactly once, so the parser reads the strings
    /// the container runtime will really be given.
    /// </summary>
    /// <remarks>
    /// A provider that fails is reported by kind alone. Its exception is not chained and its
    /// message is not repeated: a resolution failure is raised from the caller's own parameter or
    /// reference expression, and both the partial value and the message can carry the credential
    /// the resolution was for.
    /// </remarks>
    private static async Task<List<object>> ResolveContainerRuntimeArgumentsAsync(
        DocumentDBServerResource resource,
        ContainerRuntimeArgsCallbackContext context,
        DistributedApplicationExecutionContext executionContext)
    {
        var resolved = new List<object>(context.Args.Count);
        var valueProviderContext = new ValueProviderContext
        {
            Caller = resource,
            ExecutionContext = executionContext,
        };

        foreach (var argument in context.Args.ToArray())
        {
            string? value;

            try
            {
                value = argument switch
                {
                    string text => text,
                    IValueProvider provider => await provider
                        .GetValueAsync(valueProviderContext, context.CancellationToken)
                        .ConfigureAwait(false),
                    null => null,
                    _ => argument.ToString(),
                };
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                throw UnresolvedContainerRuntimeArgument(resource);
            }

            if (value is null)
            {
                continue;
            }

            resolved.Add(value);
        }

        return resolved;
    }

    /// <summary>
    /// The wrapper's own reading of a finding. Every spelling interpolated below comes from the
    /// parser's tables or from this package's own protected-variable set, so no caller token, no
    /// operand and no resolved value can reach the message.
    /// </summary>
    private static InvalidOperationException DescribeUnsafeOpenTelemetryRuntimeArgument(
        DocumentDBServerResource resource,
        DocumentDBRuntimeArgumentFinding finding) =>
        finding.Verdict switch
        {
            DocumentDBRuntimeArgumentVerdict.Storage =>
                UnsafeContainerRuntimeStorage(resource, finding.Option!),

            DocumentDBRuntimeArgumentVerdict.Entrypoint =>
                UnsafeContainerRuntimeEntrypoint(resource),

            // '--rootfs' names a root filesystem instead of an image; the terminator and a bare
            // operand are the positional the runtime reads as the image.
            DocumentDBRuntimeArgumentVerdict.Image when
                finding.Option is { } option &&
                !string.Equals(option, "--", StringComparison.Ordinal) =>
                UnsafeContainerRuntimeImageOrRootfs(resource, option),

            DocumentDBRuntimeArgumentVerdict.Image =>
                UnsafeContainerRuntimeOperand(resource),

            DocumentDBRuntimeArgumentVerdict.Environment when finding.Variable is null =>
                UnsafeContainerRuntimeEnvironment(
                    resource,
                    "the option imports or clears environment values outside the model"),

            DocumentDBRuntimeArgumentVerdict.Environment =>
                UnsafeContainerRuntimeEnvironment(
                    resource,
                    "it overrides protected container configuration"),

            DocumentDBRuntimeArgumentVerdict.UnknownOption =>
                UnsupportedContainerRuntimeOption(resource),

            DocumentDBRuntimeArgumentVerdict.MissingValue =>
                MissingContainerRuntimeOptionValue(resource, finding.Option!),

            // Every argument was resolved to a string before the reading, so nothing is deferred;
            // this is the defensive arm and is reported as the positional it would be.
            _ => UnsafeContainerRuntimeOperand(resource),
        };

    private static InvalidOperationException UnsafeContainerRuntimeStorage(
        DocumentDBServerResource resource,
        string option) =>
        new(
            $"DocumentDB resource '{resource.Name}' adds the storage-changing container runtime " +
            $"option '{option}' while the WithOpenTelemetryMetrics() compatibility wrapper is " +
            $"required. That option can add or replace mounts outside the resource model, so the " +
            $"wrapper cannot prove that its temporary configuration stays off DATA_PATH storage. " +
            $"Use the modeled mount and environment APIs where applicable, or remove the raw " +
            $"runtime option.");

    private static InvalidOperationException UnsafeContainerRuntimeEntrypoint(
        DocumentDBServerResource resource) =>
        new(
            $"DocumentDB resource '{resource.Name}' adds the container runtime option " +
            $"'--entrypoint' while the WithOpenTelemetryMetrics() compatibility wrapper is " +
            $"required. That raw option can replace the verified '/bin/bash' entrypoint after the " +
            $"resource model has been sealed. Configure no custom entrypoint, or drop " +
            $"WithOpenTelemetryMetrics() and configure telemetry from your own entrypoint.");

    private static InvalidOperationException UnsafeContainerRuntimeImageOrRootfs(
        DocumentDBServerResource resource,
        string option) =>
        new(
            $"DocumentDB resource '{resource.Name}' adds the container runtime option '{option}' " +
            $"while the WithOpenTelemetryMetrics() compatibility wrapper is required. That option " +
            $"can replace the image or root filesystem whose entrypoint and telemetry layout the " +
            $"wrapper validated. Select the image through the resource model instead.");

    private static InvalidOperationException UnsafeContainerRuntimeOperand(
        DocumentDBServerResource resource) =>
        new(
            $"DocumentDB resource '{resource.Name}' adds a positional container runtime operand " +
            $"while the WithOpenTelemetryMetrics() compatibility wrapper is required. A positional " +
            $"operand in runtime options can replace the model-selected image or root filesystem. " +
            $"The value is intentionally omitted because runtime operands may contain secrets. " +
            $"Select the image through the resource model and pass container arguments with " +
            $"WithArgs(...).");

    private static InvalidOperationException UnsupportedContainerRuntimeOption(
        DocumentDBServerResource resource) =>
        new(
            $"DocumentDB resource '{resource.Name}' adds a container runtime option outside the " +
            $"Docker and Podman run grammar understood by the WithOpenTelemetryMetrics() safety " +
            $"check. The option and its value are intentionally omitted because a deferred runtime " +
            $"argument may contain secrets. Use a supported modeled API or remove the option.");

    private static InvalidOperationException MissingContainerRuntimeOptionValue(
        DocumentDBServerResource resource,
        string option) =>
        new(
            $"DocumentDB resource '{resource.Name}' does not provide the required value for " +
            $"container runtime option '{option}'. The value is intentionally omitted because " +
            $"runtime option values may contain secrets.");

    private static InvalidOperationException UnsafeContainerRuntimeEnvironment(
        DocumentDBServerResource resource,
        string reason) =>
        new(
            $"DocumentDB resource '{resource.Name}' adds a raw container runtime environment " +
            $"override while the WithOpenTelemetryMetrics() compatibility wrapper is required, " +
            $"but {reason}. The override could invalidate the telemetry command or its DATA_PATH " +
            $"isolation after the resource model has been sealed. Use WithEnvironment(...) so " +
            $"the value is part of the validated model.");

    private static InvalidOperationException UnresolvedContainerRuntimeArgument(
        DocumentDBServerResource resource) =>
        new(
            $"DocumentDB resource '{resource.Name}' has a deferred container runtime argument that " +
            $"could not be resolved for the WithOpenTelemetryMetrics() safety check. The argument, " +
            $"its partial value and the resolution error are intentionally omitted because they " +
            $"may contain credentials or other secrets.");

    /// <summary>
    /// The storage rules' own reading of a finding.
    /// </summary>
    /// <remarks>
    /// No value the caller wrote ever reaches the message, whether it is a literal or a parameter
    /// resolved later. What is reported is the option spelling the parser's own table holds and,
    /// for an environment option, the package-owned variable name this package itself chose; an
    /// operand is never reported at all, and neither is a positional token. An operand is where a
    /// mount source, a variable's value or a password lives, and a positional token is where a
    /// caller would have written a connection string — so the rule is that a diagnostic names what
    /// this package already knew, and nothing it read.
    /// </remarks>
    private static InvalidOperationException DescribeUnsafeRuntimeArgument(
        DocumentDBServerResource resource,
        DocumentDBRuntimeArgumentFinding finding)
    {
        // Only ever a spelling from the parser's own tables, so the interpolation below cannot
        // carry anything the caller wrote.
        var option = finding.Option is { } named
            ? finding.Variable is { } variable ? $"'{named} {variable}'" : $"'{named}'"
            : null;

        var (what, recovery) = finding.Verdict switch
        {
            DocumentDBRuntimeArgumentVerdict.Storage =>
                ($"{option}, which changes what the container mounts",
                 "declare storage in the application model instead — WithDataVolume(), " +
                 "WithDataBindMount(...), WithVolume(...) or WithBindMount(...) — so the " +
                 "read-only, duplicate-mount and shared-data-directory rules can see it"),

            DocumentDBRuntimeArgumentVerdict.Environment =>
                ($"{option}, which sets, imports or clears an environment variable this package " +
                 $"has already decided",
                 $"set it through the model instead — WithDataVolume(), WithDataBindMount(...) or " +
                 $"WithEnvironment(\"{DataPathEnvVarName}\", ...) for the data directory, and the " +
                 $"userName/password parameters of AddDocumentDB(...) for the credentials"),

            DocumentDBRuntimeArgumentVerdict.Entrypoint =>
                ($"{option}, which replaces the image's entry point",
                 "leave the entry point to the image, or set it on the resource " +
                 "(ContainerResource.Entrypoint) so the model describes what runs"),

            DocumentDBRuntimeArgumentVerdict.Image =>
                (option is null
                    ? "a positional operand, which the runtime reads as the image and which would " +
                      "displace the one this run was sealed on"
                    : $"{option}, which decides what the runtime runs and would displace the image " +
                      $"this run was sealed on",
                 "choose the image with WithImage(...), WithImageTag(...), WithImageRegistry(...) " +
                 "or WithDockerfile(...) while the application model is being built"),

            _ =>
                (option is null
                    ? "a value that is only known later, in a position where the runtime reads an " +
                      "option name or the image — so it could be any of --mount, -v, --secret, " +
                      "--tmpfs, --env, --entrypoint or the image itself"
                    : $"a value that is only known later as the operand of {option}, so the " +
                      $"variable it names cannot be read without resolving it",
                 "pass option names as literal strings; a deferred value is fine as the operand of " +
                 "one, as in WithContainerRuntimeArgs(\"--network\", network)"),
        };

        return new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' passes the container-runtime argument {what}. " +
            $"Container-runtime arguments go straight to the container runtime ahead of the image, " +
            $"so they are not part of the application model and none of this package's storage " +
            $"rules can see them: a read-only mount added this way starts a container DocumentDB " +
            $"cannot initialise, a shared one puts two clusters on one data directory, and a " +
            $"replaced entry point or data directory silently discards everything that was checked. " +
            $"The resource is failed instead of being started on storage that was never judged. " +
            $"No value from the argument is reported here, because that is where a credential would " +
            $"be. Recovery: {recovery}.");
    }

    /// <summary>
    /// The container entrypoint options that consume the token after them, so that a deferred
    /// token in that position is an operand rather than a possible <c>--data-path</c>.
    /// </summary>
    /// <remarks>
    /// Taken from the entrypoint's own argument loop from <c>0.112.0</c> through <c>1.3.0</c>.
    /// <c>--toast-compression</c> exists in <c>0.116.0</c> and from <c>1.0.0</c>.
    /// <c>--usage-telemetry</c> arrived in <c>1.0.0</c> and <c>--password-file</c> in <c>1.3.0</c>.
    /// Older images reject these options, so including them here only affects which token
    /// the guard reads as an operand.
    /// Options that take no operand (<c>-h</c>, <c>--help</c>, <c>--skip-init-data</c>,
    /// <c>--disable-extended-rum</c>, <c>--disable-usage-telemetry</c>) are deliberately
    /// absent: the token after one of those is read as the next option name. An option a future
    /// image adds is absent too, which fails the deferred token closed — the safe direction.
    /// </remarks>
    private static readonly HashSet<string> s_valueTakingEntrypointOptions = new(StringComparer.Ordinal)
    {
        "--allow-external-connections",
        "--cert-path",
        "--create-user",
        "--documentdb-port",
        "--enable-telemetry",
        "--init-data",
        "--init-data-path",
        "--key-file",
        "--log-level",
        "--owner",
        "--password",
        "--password-file",
        "--pg-port",
        "--start-pg",
        "--tlsMode",
        "--toast-compression",
        "--usage-telemetry",
        "--username",
    };

    private static string SharedDataDirectoryMessage(
        IResource resource,
        IResource other,
        string description,
        bool interlocked,
        bool explicitStartNote)
    {
        var consequence = interlocked
            ? "DocumentDB v" + DocumentDBContainerImageTags.MinimumDeclaredDataVolumeVersion +
              " and later claim the data directory with an exclusive lock, because two PostgreSQL " +
              "instances on one data directory would corrupt it, so whichever container starts " +
              "second exits immediately with 'Error: another DocumentDB container is already using " +
              "the data directory'."
            : "At least one of the two runs an image with no data-directory interlock (DocumentDB " +
              "before v" + DocumentDBContainerImageTags.MinimumDeclaredDataVolumeVersion +
              ", an unrecognised tag, a custom image, a Dockerfile build, or an image pinned by " +
              "digest, whose version the tag beside it does not settle), so nothing refuses the " +
              "second start: two PostgreSQL instances would open the same data directory and " +
              "corrupt it silently.";

        var explicitStart = explicitStartNote
            ? " One of the two is started manually (WithExplicitStart()), so this is reported as a " +
              "warning rather than a failure — but only one of them may hold the directory at a time."
            : string.Empty;

        return
            $"DocumentDB resource '{resource.Name}' and DocumentDB resource '{other.Name}' both use " +
            $"the same {description} as their data directory. {consequence}{explicitStart} " +
            $"Recovery: give each resource its own storage (for example " +
            $"WithDataVolume(name: \"{resource.Name}-data\")).";
    }

    private static string InvalidDataPathMessage(IResource resource, string dataPath, string reason) =>
        $"DocumentDB resource '{resource.Name}' sets {DataPathEnvVarName} to '{dataPath}', which " +
        $"{reason}. The container writes its PostgreSQL cluster to that path, so the value is " +
        $"rejected before the container is created rather than left to fail as an opaque mount or " +
        $"permission error. Recovery: set {DataPathEnvVarName} to an absolute path below the " +
        $"container root, or leave it to WithDataVolume()/WithDataBindMount(...), which mount the " +
        $"container default '{DefaultMountedDataPath}'.";

    /// <summary>
    /// Whether the resource resolves to a curated <c>documentdb-local</c> image new enough to
    /// declare <c>/data</c> as a container volume and to claim the data directory with an
    /// exclusive lock. Custom images, unrecognised tags and images built from the caller's own
    /// Dockerfile resolve to <see langword="false"/>: the package cannot know what they do, so it
    /// neither promises the interlock nor warns about an image volume that may not exist.
    /// </summary>
    private static bool ResolvesToDataVolumeAwareImage(IResource resource) =>
        ResolveEffectiveImage(resource).KnownVersion is { } version &&
        version >= DocumentDBContainerImageTags.MinimumDeclaredDataVolumeVersion;

    /// <summary>
    /// Which DocumentDB resources hold which piece of host storage as their data directory, for
    /// one application model.
    /// </summary>
    /// <remarks>
    /// Registration happens from inside each resource's own configuration pipeline, so the answer
    /// is built from what each resource really resolved rather than from a peer's annotations read
    /// from the outside. Every resource that reaches a piece of storage is recorded, including one
    /// whose pairing was only a warning, so a later resource is judged against all of them and the
    /// verdict does not depend on which pipeline ran first. A resource that re-registers (Aspire
    /// re-evaluates callbacks on restart) keeps its registration, and one that moves to different
    /// storage releases the old one.
    /// </remarks>
    private sealed class DataStorageCoordinator
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IDistributedApplicationBuilder, DataStorageCoordinator> s_byApplication = new();

        private readonly object _lock = new();
        private readonly Dictionary<string, List<DocumentDBServerResource>> _holdersByKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _keyByResource = new(StringComparer.Ordinal);

        public static DataStorageCoordinator For(IDistributedApplicationBuilder builder) =>
            s_byApplication.GetValue(builder, static _ => new DataStorageCoordinator());

        /// <summary>
        /// Records <paramref name="resource"/> against <paramref name="key"/> and returns the
        /// resources already recorded against it.
        /// </summary>
        public IReadOnlyList<DocumentDBServerResource> Register(string key, DocumentDBServerResource resource)
        {
            lock (_lock)
            {
                if (_keyByResource.TryGetValue(resource.Name, out var previous) &&
                    !string.Equals(previous, key, StringComparison.Ordinal) &&
                    _holdersByKey.TryGetValue(previous, out var previousHolders))
                {
                    previousHolders.RemoveAll(held => ReferenceEquals(held, resource));
                }

                _keyByResource[resource.Name] = key;

                if (!_holdersByKey.TryGetValue(key, out var holders))
                {
                    _holdersByKey[key] = holders = [];
                }

                var peers = holders.Where(held => !ReferenceEquals(held, resource)).ToList();

                if (!holders.Any(held => ReferenceEquals(held, resource)))
                {
                    holders.Add(resource);
                }

                return peers;
            }
        }
    }

    /// <summary>
    /// Configures the DocumentDB Local container log level.
    /// </summary>
    /// <remarks>
    /// Starting with DocumentDB <c>0.114.0</c>, the gateway reads
    /// <c>DOCUMENTDB_LOG_LEVEL</c> as a tracing filter. This makes the API observably effective on
    /// the current default image. The legacy <c>LOG_LEVEL</c> variable is also set
    /// because the Local image entrypoint validates that contract; from <c>1.2.0</c> the entrypoint
    /// copies it into <c>DOCUMENTDB_LOG_LEVEL</c> only when neither that nor <c>RUST_LOG</c> is set,
    /// and this method always sets <c>DOCUMENTDB_LOG_LEVEL</c>. Images through <c>0.113.0</c> treat this API as a verbosity no-op.
    /// <see cref="DocumentDBLogLevel.Quiet"/> remains mapped to <c>quiet</c> for API compatibility.
    /// It is not a tracing level: on <c>0.114.0</c> and later it becomes newly effective because
    /// the gateway parses it as an unmatched target directive, which suppresses gateway output but
    /// depends on upstream filter semantics.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="logLevel">The log level to configure.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    public static IResourceBuilder<DocumentDBServerResource> WithLogLevel(this IResourceBuilder<DocumentDBServerResource> builder, DocumentDBLogLevel logLevel)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithDocumentDBEnvironment(context =>
        {
            var value = logLevel.ToEnvironmentValue();
            context.EnvironmentVariables[LogLevelEnvVarName] = value;
            context.EnvironmentVariables[LegacyLogLevelEnvVarName] = value;
        });
    }

    /// <summary>
    /// Mounts custom initialization scripts into the DocumentDB Local container.
    /// </summary>
    /// <remarks>
    /// The provided directory is bind-mounted at <c>/init_doc_db.d</c>, and the built-in sample data
    /// initialization is implicitly disabled so the mounted scripts are the only initialization source.
    /// From <c>0.116.0</c> the image records attempts in the data directory and skips scripts
    /// already attempted. From <c>1.3.0</c> it also skips scripts if the volume already holds
    /// collections and records the skip in <c>custom_data_succeeded</c>.
    /// After a partial failure, restarting with the scripts mounted on <c>1.3.0</c> leaves the
    /// image health probe unhealthy even when Aspire's authenticated ping succeeds. Use a fresh
    /// volume to retry the corrected scripts.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="source">The source directory on the host to mount into the container.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    public static IResourceBuilder<DocumentDBServerResource> WithInitData(this IResourceBuilder<DocumentDBServerResource> builder, string source)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(source);

        return builder
            .WithBindMount(source, InitDataMountPath, isReadOnly: true)
            .WithDocumentDBEnvironment(context =>
            {
                context.EnvironmentVariables[InitDataEnvVarName] = "false";
                context.EnvironmentVariables[InitDataPathEnvVarName] = InitDataMountPath;
                context.EnvironmentVariables[SkipInitDataEnvVarName] = "true";
            });
    }

    /// <summary>
    /// Disables the built-in sample data initialization performed by the DocumentDB Local container.
    /// </summary>
    /// <remarks>
    /// Custom scripts configured through <see cref="WithInitData"/> are unaffected and still run
    /// for a new data volume.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    public static IResourceBuilder<DocumentDBServerResource> WithoutSampleData(this IResourceBuilder<DocumentDBServerResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithDocumentDBEnvironment(context =>
        {
            context.EnvironmentVariables[InitDataEnvVarName] = "false";
            context.EnvironmentVariables[SkipInitDataEnvVarName] = "true";
        });
    }

    /// <summary>
    /// Disables the <c>extended_rum</c> index access method in the DocumentDB Local container
    /// by setting <c>DISABLE_EXTENDED_RUM=true</c>.
    /// </summary>
    /// <remarks>
    /// Effective in DocumentDB <c>v0.111-0</c> through <c>v0.114-0</c>. Older images ignore the
    /// environment variable. From <c>v0.116-0</c> the image installs <c>documentdb_extended_rum</c>
    /// on a new data volume regardless, and <c>v1.0-0</c> also logs a deprecation warning.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    public static IResourceBuilder<DocumentDBServerResource> WithoutExtendedRum(this IResourceBuilder<DocumentDBServerResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithDocumentDBEnvironment(context =>
        {
            context.EnvironmentVariables[DisableExtendedRumEnvVarName] = "true";
        });
    }

    /// <summary>
    /// Turns off the DocumentDB Local container's usage telemetry by setting
    /// <c>DOCUMENTDB_USAGE_TELEMETRY=false</c>.
    /// </summary>
    /// <remarks>
    /// From <c>v1.0-0</c> the image reports its version, platform and CPU architecture at
    /// startup and hourly to an analytics provider, which also sees the host's network address.
    /// Older images ignore the variable. This is separate
    /// from the gateway's OpenTelemetry metrics configured by <see cref="WithOpenTelemetryMetrics"/>.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    public static IResourceBuilder<DocumentDBServerResource> WithoutUsageTelemetry(this IResourceBuilder<DocumentDBServerResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithDocumentDBEnvironment(context =>
        {
            context.EnvironmentVariables[UsageTelemetryEnvVarName] = "false";
        });
    }

    /// <summary>
    /// Disables the DocumentDB Local container's automatic user creation by setting the
    /// upstream <c>CREATE_USER=false</c> environment variable.
    /// </summary>
    /// <remarks>
    /// From <c>1.3.0</c> this also prevents the image from resetting an existing user's password
    /// to the configured value at startup. Supply that user's current credentials to
    /// <see cref="AddDocumentDB(IDistributedApplicationBuilder, string, int?, IResourceBuilder{ParameterResource}?, IResourceBuilder{ParameterResource}?)"/>.
    /// <para>
    /// For curated images <c>0.112.0</c> and older, built-in sample initialization is enabled by
    /// default. On a fresh container, this method must be paired with
    /// <see cref="WithoutSampleData"/> so the default initialization does not require the skipped
    /// credentials.
    /// </para>
    /// <para>
    /// For images from <c>0.113.0</c> onward, including <c>1.0.0</c>, built-in sample
    /// initialization does not run unless requested. A fresh container can therefore remain
    /// running with user creation disabled when no initialization requiring those credentials is
    /// requested. The generated connection strings still will not authenticate unless the user
    /// already exists, typically in persisted storage created through <see cref="WithDataVolume"/>
    /// or <see cref="WithDataBindMount"/>.
    /// </para>
    /// <para>
    /// On every version, requested built-in sample initialization and custom scripts mounted
    /// through <see cref="WithInitData"/> authenticate using the configured credentials. If the
    /// skipped user does not already exist, that initialization can fail and cause the container
    /// to exit. <see cref="WithoutSampleData"/> disables only the built-in sample data; it does
    /// not disable custom initialization scripts.
    /// </para>
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    public static IResourceBuilder<DocumentDBServerResource> WithoutUserCreation(this IResourceBuilder<DocumentDBServerResource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithDocumentDBEnvironment(context =>
        {
            context.EnvironmentVariables[CreateUserEnvVarName] = "false";
        });
    }

    /// <summary>
    /// Mounts a custom TLS certificate and key into the DocumentDB Local container.
    /// </summary>
    /// <remarks>
    /// The certificate and key files are mounted at distinct container paths so that
    /// they do not collide even if their host file names are identical.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="certPath">The certificate file to mount into the container.</param>
    /// <param name="keyPath">The private key file to mount into the container.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    public static IResourceBuilder<DocumentDBServerResource> WithTlsCertificate(this IResourceBuilder<DocumentDBServerResource> builder, string certPath, string keyPath)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(certPath);
        ArgumentException.ThrowIfNullOrEmpty(keyPath);

        var certTargetPath = GetMountedFilePath(certPath, nameof(certPath), "documentdb-cert-");
        var keyTargetPath = GetMountedFilePath(keyPath, nameof(keyPath), "documentdb-key-");

        return builder
            .WithBindMount(certPath, certTargetPath, isReadOnly: true)
            .WithBindMount(keyPath, keyTargetPath, isReadOnly: true)
            .WithDocumentDBEnvironment(context =>
            {
                context.EnvironmentVariables[CertPathEnvVarName] = certTargetPath;
                context.EnvironmentVariables[KeyFileEnvVarName] = keyTargetPath;
            });
    }

    /// <summary>
    /// Sets the legacy DocumentDB Local <c>ENABLE_TELEMETRY</c> environment variable.
    /// </summary>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="enabled">The value to write to <c>ENABLE_TELEMETRY</c>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// This setting has no effect on gateway metrics from <c>0.112.0</c> through <c>1.2.0</c>.
    /// From <c>1.3.0</c> calling <c>WithTelemetry()</c> with its default value of <c>true</c>
    /// has the same effect as <c>--enable-telemetry true</c>. The Local entrypoint sets
    /// <c>OTEL_METRICS_ENABLED=true</c> unless that variable already has a value. Without
    /// an endpoint the gateway targets <c>http://localhost:4317</c> inside the container.
    /// <see cref="WithOpenTelemetryMetrics"/> sets the switch explicitly and wins in either
    /// call order. Use <see cref="WithoutUsageTelemetry"/> for the separate usage reporting.
    /// </remarks>
    [Obsolete(
        "WithTelemetry() has no effect on gateway metrics from DocumentDB 0.112.0 through 1.2.0 " +
        "and can enable them from 1.3.0. Use " +
        "WithOpenTelemetryMetrics(...) for OTLP metrics. This member is kept for binary " +
        "compatibility and may be removed in a future release.",
        error: false,
        DiagnosticId = "ASPIREDOCDB0001",
        UrlFormat = "https://github.com/microsoft/azure-databases-aspire/blob/main/docs/configuration.md#withtelemetry-obsolete")]
    public static IResourceBuilder<DocumentDBServerResource> WithTelemetry(this IResourceBuilder<DocumentDBServerResource> builder, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithDocumentDBEnvironment(context =>
        {
            context.EnvironmentVariables[EnableTelemetryEnvVarName] = enabled ? "true" : "false";
        });
    }

    /// <summary>
    /// Enables OpenTelemetry metrics export from the DocumentDB gateway via OTLP/gRPC.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Requires container image v0.112-0 or later. This API configures metrics only. The
    /// gateway also supports tracing in v0.116-0 and later, but this package does not yet
    /// expose a typed tracing API.
    /// </para>
    /// <para>
    /// The container default for <c>OTEL_METRICS_ENABLED</c> is <c>false</c>; calling this method
    /// flips it to <c>true</c> unless <paramref name="enabled"/> is explicitly set to <c>false</c>.
    /// </para>
    /// <para>
    /// Starting with DocumentDB v0.116-0, the gateway resolves telemetry settings as
    /// <em>JSON &gt; environment variable &gt; default</em>, reading them from
    /// <c>SetupConfiguration.json</c>. The shipped file pins metrics off through <c>1.2.0</c>.
    /// From <c>1.3.0</c> the stock file omits both signal sections. The gateway reads
    /// <c>OTEL_METRICS_ENABLED</c> and <c>OTEL_TRACES_ENABLED</c> independently, both off by
    /// default. <c>AddDocumentDB</c> does not call <c>WithOtlpExporter()</c>. An Aspire-supplied
    /// endpoint alone enables neither signal. Traces use <c>OTEL_EXPORTER_OTLP_TRACES_ENDPOINT</c>,
    /// then <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>, then <c>http://localhost:4317</c> inside the
    /// container. The shipped <c>TelemetryOptions.ServiceName</c> still takes precedence over
    /// <c>OTEL_SERVICE_NAME</c>.
    /// </para>
    /// <para>
    /// On official <c>documentdb-local</c> images from <c>0.116.0</c> this method
    /// wraps the entrypoint so the container starts from a copy of the configuration with the
    /// shadowing keys removed. The copy is derived from the same directory
    /// the image's own entrypoint would read: an explicit <c>CONFIG_DIR</c>, else the packaged
    /// <c>/etc/documentdb/gateway</c> layout when present, else
    /// <c>$GATEWAY_HOME/pg_documentdb_gw</c>.
    /// </para>
    /// <para>
    /// The wrapper is applied for <c>enabled: false</c> as well, because a caller-supplied
    /// configuration file can turn metrics on from JSON and an explicit
    /// <c>enabled: false</c> has to win. The <c>TelemetryOptions.Metrics</c> object is removed
    /// whole, since this API owns that signal and any surviving key - including one a later
    /// gateway release adds - would re-pin a setting ahead of the environment precedence
    /// documented below, such as the <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> fallback. The shared
    /// identity keys are removed only
    /// when the corresponding parameter was explicitly supplied on some call, and
    /// <c>TelemetryOptions.Tracing</c> is never touched.
    /// </para>
    /// <para>
    /// Because the gateway builds one OpenTelemetry <c>Resource</c> for all signals, supplying
    /// <paramref name="serviceName"/> or <paramref name="serviceVersion"/> removes the shared
    /// JSON identity and therefore changes the identity of exported traces too, not only metrics.
    /// Omit them to keep the identity the configuration file specifies.
    /// </para>
    /// <para>
    /// The wrapper is expressed purely as the container <c>entrypoint</c> and <c>args</c>, both of
    /// which round-trip through the Aspire manifest, so publish mode, <c>azd</c> and direct run
    /// mode all execute the same thing. Custom images, tags outside the <c>pg{NN}-X.Y.Z</c>
    /// grammar and resources built from your own Dockerfile are left completely untouched — the
    /// last of those even when the resource's image annotation names the official image and a
    /// recognised tag, because what runs is the build output; private mirrors of the official
    /// image are not, because only the registry differs. Pinning the official image by digest throws, because the
    /// digest makes the version opaque and both applying and skipping the wrapper on a guess are
    /// silently wrong. Supplying your own container entrypoint on the same resource also throws,
    /// because the two cannot both own the container command. The wrapper needs <c>bash</c> and
    /// <c>jq</c>, which the official image provides; it fails the container start with a
    /// diagnostic rather than starting without the override if either is missing.
    /// </para>
    /// <para>
    /// Merge semantics across multiple calls on the same builder:
    /// <list type="bullet">
    ///   <item>
    ///     <paramref name="enabled"/> is non-nullable and is therefore written on every call.
    ///     The last call's value wins (defaulting to <c>true</c> when omitted), even if a
    ///     previous call set it to <c>false</c>.
    ///   </item>
    ///   <item>
    ///     All other parameters are nullable; later calls override only the environment variables
    ///     they explicitly set, and values from earlier calls are preserved for parameters left
    ///     at <see langword="null"/>.
    ///   </item>
    /// </list>
    /// </para>
    /// <para>
    /// When <paramref name="endpoint"/> is omitted, the gateway checks
    /// <c>OTEL_EXPORTER_OTLP_METRICS_ENDPOINT</c>, then <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>,
    /// then <c>http://localhost:4317</c> inside the container. An endpoint supplied by Aspire
    /// can direct an enabled signal, but setting the endpoint alone enables neither metrics
    /// nor tracing. This method sets <c>OTEL_METRICS_ENABLED</c> explicitly.
    /// </para>
    /// <para>
    /// <paramref name="exportInterval"/> and <paramref name="timeout"/> are written as integer
    /// milliseconds via <see cref="CultureInfo.InvariantCulture"/>. Values smaller than one
    /// millisecond (sub-ms ticks) truncate to <c>0</c>; callers should pass whole-millisecond or
    /// larger granularities.
    /// </para>
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="endpoint">
    /// OTLP/gRPC endpoint of the collector that should receive metrics. When provided, sets
    /// <c>OTEL_EXPORTER_OTLP_METRICS_ENDPOINT</c> (which takes precedence over the generic
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> per the OpenTelemetry specification). Defaults to
    /// <see langword="null"/> to preserve any existing endpoint settings.
    /// </param>
    /// <param name="enabled">
    /// Whether metrics export is enabled. Sets <c>OTEL_METRICS_ENABLED</c>. Defaults to
    /// <see langword="true"/>: opting into this method clearly indicates the caller wants metrics on.
    /// </param>
    /// <param name="exportInterval">
    /// How often the gateway flushes accumulated metrics to the collector. When provided, sets
    /// <c>OTEL_METRIC_EXPORT_INTERVAL</c> (milliseconds, integer). Must be non-negative.
    /// </param>
    /// <param name="timeout">
    /// Per-export request timeout. When provided, sets <c>OTEL_EXPORTER_OTLP_METRICS_TIMEOUT</c>
    /// (milliseconds, integer). Must be non-negative.
    /// </param>
    /// <param name="serviceName">
    /// Logical service name attached to the telemetry. When provided, sets
    /// <c>OTEL_SERVICE_NAME</c> and, on affected images, removes the shared
    /// <c>TelemetryOptions.ServiceName</c> so this value wins for every signal.
    /// </param>
    /// <param name="serviceVersion">
    /// Logical service version attached to the telemetry. When provided, sets
    /// <c>OTEL_SERVICE_VERSION</c> and, on affected images, removes the shared
    /// <c>TelemetryOptions.ServiceVersion</c> so this value wins for every signal.
    /// </param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="endpoint"/>, <paramref name="serviceName"/>, or <paramref name="serviceVersion"/>
    /// is provided but is empty or whitespace.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="exportInterval"/> or <paramref name="timeout"/> is negative.
    /// </exception>
    /// <example>
    /// <code>
    /// var server = builder.AddDocumentDB("documentdb")
    ///                     .WithOpenTelemetryMetrics(
    ///                         endpoint: "http://otel-collector:4317",
    ///                         exportInterval: TimeSpan.FromSeconds(30));
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> WithOpenTelemetryMetrics(
        this IResourceBuilder<DocumentDBServerResource> builder,
        string? endpoint = null,
        bool enabled = true,
        TimeSpan? exportInterval = null,
        TimeSpan? timeout = null,
        string? serviceName = null,
        string? serviceVersion = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (endpoint is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        }

        if (serviceName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        }

        if (serviceVersion is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(serviceVersion);
        }

        if (exportInterval is { } ei)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(ei, TimeSpan.Zero, nameof(exportInterval));
        }

        if (timeout is { } to)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(to, TimeSpan.Zero, nameof(timeout));
        }

        EnsureOpenTelemetryGatewayConfiguration(
            builder,
            serviceName is not null,
            serviceVersion is not null);

        return builder.WithDocumentDBEnvironment(context =>
        {
            context.EnvironmentVariables[OtelMetricsEnabledEnvVarName] = enabled ? "true" : "false";

            if (endpoint is not null)
            {
                context.EnvironmentVariables[OtelExporterOtlpMetricsEndpointEnvVarName] = endpoint;
            }

            if (exportInterval is { } interval)
            {
                context.EnvironmentVariables[OtelMetricExportIntervalEnvVarName] =
                    ((long)interval.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
            }

            if (timeout is { } timeoutValue)
            {
                context.EnvironmentVariables[OtelExporterOtlpMetricsTimeoutEnvVarName] =
                    ((long)timeoutValue.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
            }

            if (serviceName is not null)
            {
                context.EnvironmentVariables[OtelServiceNameEnvVarName] = serviceName;
            }

            if (serviceVersion is not null)
            {
                context.EnvironmentVariables[OtelServiceVersionEnvVarName] = serviceVersion;
            }
        });
    }

    /// <summary>
    /// Wires the gateway configuration override that keeps the OpenTelemetry environment
    /// variables authoritative on images whose <c>SetupConfiguration.json</c> pins telemetry.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The override is a container entrypoint wrapper rather than an injected container file
    /// because only <c>entrypoint</c> and <c>args</c> round-trip through the Aspire manifest, so
    /// the same mechanism is emitted verbatim for run mode, the manifest/azd path, and every
    /// other publisher. The wrapper derives a copy of the configuration the container would have
    /// used, deletes only the keys this package's environment variables have to win over, points
    /// <c>CONFIG_DIR</c> at the copy, and execs the image's own entrypoint.
    /// </para>
    /// <para>
    /// It is wired whenever the API is called at all, not only when metrics end up enabled: a
    /// caller-supplied configuration file can enable metrics from JSON, and
    /// <c>enabled: false</c> has to beat that.
    /// </para>
    /// <para>
    /// Both halves of the wrapper are resolved lazily against the resource's final image, because
    /// the image tag is routinely selected after this method runs (for example
    /// <c>WithOpenTelemetryMetrics().WithDocumentDBVersion(...)</c>). The entrypoint is applied
    /// from <see cref="BeforeStartEvent"/>, which the manifest publisher raises before it
    /// serializes the resource — and which is the last phase that can still change the entrypoint
    /// a manifest carries, because the publisher writes <c>entrypoint</c> before it evaluates
    /// <c>args</c>. The arguments come from the terminal command-line guard
    /// (<see cref="EnsureTerminalGuard"/>), which is the last command-line callback the
    /// resource has and fails the resource if it is not.
    /// </para>
    /// </remarks>
    private static void EnsureOpenTelemetryGatewayConfiguration(
        IResourceBuilder<DocumentDBServerResource> builder,
        bool serviceNameConfigured,
        bool serviceVersionConfigured)
    {
        var configuration = builder.Resource.Annotations
            .OfType<OpenTelemetryGatewayConfigurationAnnotation>()
            .SingleOrDefault();

        var firstCall = configuration is null;
        configuration ??= new OpenTelemetryGatewayConfigurationAnnotation();

        // The set of explicitly supplied identity parameters accumulates across calls, matching
        // how the environment variables those parameters write merge.
        configuration.ServiceNameConfigured |= serviceNameConfigured;
        configuration.ServiceVersionConfigured |= serviceVersionConfigured;

        if (!firstCall)
        {
            return;
        }

        builder.Resource.Annotations.Add(configuration);

        builder.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            if (ResolveOpenTelemetryGatewayConfigurationRequirement(builder.Resource) !=
                GatewayConfigurationRequirement.Required)
            {
                return Task.CompletedTask;
            }

            if (configuration.EntrypointOwned)
            {
                // A later event must find the entrypoint this wrapper installed. Anything else
                // means the resource was re-pointed after the wrapper took ownership.
                if (!string.Equals(builder.Resource.Entrypoint, GatewayConfigurationShell, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"DocumentDB resource '{builder.Resource.Name}' replaced the container " +
                        $"entrypoint installed by WithOpenTelemetryMetrics() with " +
                        $"'{builder.Resource.Entrypoint ?? "<none>"}'. SetupConfiguration.json " +
                        $"can override the OpenTelemetry environment variables on DocumentDB " +
                        $"v{FirstGatewayTelemetryConfigurationVersion} and later.");
                }

                return Task.CompletedTask;
            }

            if (builder.Resource.Entrypoint is { } callerEntrypoint)
            {
                throw new InvalidOperationException(
                    $"DocumentDB resource '{builder.Resource.Name}' sets the container " +
                    $"entrypoint to '{callerEntrypoint}', but WithOpenTelemetryMetrics() has " +
                    $"to own the entrypoint on DocumentDB " +
                    $"v{FirstGatewayTelemetryConfigurationVersion} and later. Telemetry settings " +
                    $"in SetupConfiguration.json take precedence over OTEL_* environment " +
                    $"variables. Recovery: drop the custom entrypoint, or drop " +
                    $"WithOpenTelemetryMetrics() and configure telemetry from your own " +
                    $"entrypoint.");
            }

            builder.Resource.Entrypoint = GatewayConfigurationShell;
            configuration.EntrypointOwned = true;
            return Task.CompletedTask;
        });

        var guard = EnsureTerminalGuard(builder);

        guard.AddCommandLineStep(TerminalCommandLineOpenTelemetryWrapperRank, state =>
        {
            if (ResolveOpenTelemetryGatewayConfigurationRequirement(builder.Resource) !=
                GatewayConfigurationRequirement.Required)
            {
                return;
            }

            // The arguments are only meaningful to the entrypoint this wrapper installs. This step
            // runs from the resource's last command-line callback, after every event subscriber
            // and lifecycle hook, so it is the last point at which one that replaced the
            // entrypoint later in the same startup can still be caught - after which these
            // arguments would be spliced into someone else's command line.
            if (!configuration.EntrypointOwned ||
                !string.Equals(builder.Resource.Entrypoint, GatewayConfigurationShell, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"DocumentDB resource '{builder.Resource.Name}' resolved container arguments " +
                    $"with the container entrypoint set to " +
                    $"'{builder.Resource.Entrypoint ?? "<image default>"}' instead of the " +
                    $"'{GatewayConfigurationShell}' wrapper WithOpenTelemetryMetrics() installs. " +
                    $"On DocumentDB v{FirstGatewayTelemetryConfigurationVersion} and later that " +
                    $"wrapper is what makes the OTEL_* environment variables authoritative over " +
                    $"SetupConfiguration.json, and its arguments mean nothing to any other " +
                    $"entrypoint. Recovery: stop overriding the entrypoint of this resource - " +
                    $"including from a BeforeStartEvent subscriber or lifecycle hook - or drop " +
                    $"WithOpenTelemetryMetrics() and configure telemetry from your own " +
                    $"entrypoint.");
            }

            var script = BuildOpenTelemetryGatewayConfigurationScript(builder.Resource, configuration);

            state.Args.Insert(0, GatewayConfigurationShellArgumentZero);
            state.Args.Insert(0, script);
            state.Args.Insert(0, GatewayConfigurationShellCommandOption);
            state.WrapperScript = script;
        });

        guard.AddCommandLineValidation(state => ValidateOpenTelemetryGatewayCommand(builder.Resource, state));
    }

    /// <summary>
    /// Returns the resource's terminal guard, installing it the first time it is asked for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This package owns exactly one <see cref="CommandLineArgsCallbackAnnotation"/>, one
    /// <see cref="ContainerRuntimeArgsCallbackAnnotation"/>, and one
    /// <see cref="ManifestPublishingCallbackAnnotation"/> per resource. Everything it needs to do
    /// to the container command line is a step of that one command-line callback, ordered by rank,
    /// followed by the validations that judge the finished list. One callback per pipeline is what
    /// makes the contract expressible at all: Aspire evaluates callbacks in annotation order over
    /// one shared value, so "last" is a single position, and two package callbacks that each
    /// demanded it would be an impossible requirement rather than a check.
    /// </para>
    /// <para>
    /// Being last is established at every phase and then verified. The callbacks are appended when
    /// the API that needs them is called, and moved back to the end of their pipelines at
    /// <see cref="BeforeStartEvent"/> — which covers every builder-time <c>WithArgs</c> and
    /// <c>WithEnvironment</c>, whatever the call order, in run and publish mode alike — then again
    /// at <see cref="ResourceEndpointsAllocatedEvent"/> and
    /// <see cref="BeforeResourceStartedEvent"/>, the last per-resource phases a run publishes.
    /// Anything appended after that is caught by the checks themselves.
    /// </para>
    /// <para>
    /// Position alone is not enough, because Aspire caches each callback's result for the run. A
    /// caller who builds the resource's configuration through the public
    /// <see cref="ExecutionConfigurationBuilder"/> — from an
    /// <see cref="Lifecycle.IDistributedApplicationLifecycleHook"/>, say — and only then changes
    /// the model gets a validated answer recorded before the change and reused after it. That is
    /// what the seal is for: the command-line callback records what the resource looked like when
    /// it produced its result, and the two checkpoints Aspire never caches compare it.
    /// </para>
    /// <list type="bullet">
    /// <item><description>Run: the container-runtime-arguments callback. Aspire re-invokes those on
    /// every container creation without caching, and it does so after the last opportunity a
    /// caller has to change anything — a caller's own runtime-arguments callback — and before the
    /// container's command, arguments and environment are read.</description></item>
    /// <item><description>Publish: the manifest callback itself. A publishing-pipeline prerequisite
    /// re-establishes it after every <see cref="Publishing.BeforePublishEvent"/> subscriber has
    /// completed, so a normal model event cannot replace or shadow the checkpoint; the callback
    /// then verifies while Aspire serializes the resource.</description></item>
    /// </list>
    /// <para>
    /// The annotation instances are moved, never re-created, so Aspire's per-callback result cache
    /// is untouched: the steps are evaluated exactly once per run and re-evaluated on restart,
    /// which is what keeps a deferred or secret-bearing value from being resolved twice.
    /// </para>
    /// </remarks>
    private static TerminalGuardAnnotation EnsureTerminalGuard(
        IResourceBuilder<DocumentDBServerResource> builder)
    {
        var resource = builder.Resource;

        if (resource.Annotations.OfType<TerminalGuardAnnotation>().LastOrDefault() is { } installed)
        {
            return installed;
        }

        var guard = new TerminalGuardAnnotation();

        guard.CommandLineCallback = new CommandLineArgsCallbackAnnotation(context =>
        {
            EnsureTerminalCallbackRunsLast(resource, guard.CommandLineCallback, "command-line");
            var state = guard.RunCommandLine(context);
            guard.Seal = CaptureTerminalConfigurationSeal(resource, state);
            return Task.CompletedTask;
        });

        guard.RuntimeCheckpoint = new ContainerRuntimeArgsCallbackAnnotation(async context =>
        {
            EnsureTerminalCallbackRunsLast(resource, guard.RuntimeCheckpoint, "container-runtime-arguments");

            // Being last is also what makes context.Args final: every other callback has already
            // contributed, so this is the line the container runtime will be given.
            await ValidateContainerRuntimeArgumentsAsync(
                resource,
                context,
                builder.ApplicationBuilder.ExecutionContext).ConfigureAwait(false);

            // The image the orchestrator prepared, not the annotation as it now reads.
            VerifyImageSeal(resource);
            VerifyTerminalCheckpoint(resource, guard);
        });

        guard.ManifestCheckpoint = new ManifestPublishingCallbackAnnotation(async context =>
        {
            VerifyTerminalCheckpoint(resource, guard);

            // Aspire writes a container's image, entrypoint and mounts before it evaluates the
            // environment callbacks, so the structure this checkpoint just judged is only the
            // structure the manifest describes for as long as nothing changes it while the writer
            // is running. A supported WithEnvironment(...) callback can add, remove or replace a
            // mount, re-point an endpoint, swap the image or re-point the registry it is pulled
            // from, all from inside that evaluation. A caller's own writer, which this checkpoint
            // delegates to below, can do exactly the same.
            var structure = CaptureManifestStructure(resource);

            // Whatever would have written this resource had the checkpoint not been installed
            // still writes it, so the manifest is byte-for-byte the one Aspire would have
            // produced. A caller's own writer is honoured; with none, this is a container.
            var displaced = resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>()
                .LastOrDefault(annotation => !ReferenceEquals(annotation, guard.ManifestCheckpoint));

            if (displaced is null)
            {
                await context.WriteContainerAsync(resource).ConfigureAwait(false);
            }
            else if (displaced.Callback is { } callback)
            {
                await callback(context).ConfigureAwait(false);
            }

            VerifyManifestStructureUnchanged(resource, structure);

            // The command-line and storage verdicts are recorded while those pipelines are
            // evaluated, which for this resource happens inside the call above. Re-checking here is
            // what judges a verdict that did not exist when this callback started.
            VerifyTerminalCheckpoint(resource, guard);
        });

        resource.Annotations.Add(guard);
        resource.Annotations.Add(guard.CommandLineCallback);
        resource.Annotations.Add(guard.RuntimeCheckpoint);
        resource.Annotations.Add(new DocumentDBManifestCheckpointAnnotation(guard.ManifestCheckpoint));
        EstablishManifestCheckpoint(resource, guard.ManifestCheckpoint);

        void RetakeLastPosition() => RetakeTerminalGuardPositions(resource, guard);

        builder.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            RetakeLastPosition();
            return Task.CompletedTask;
        });

        builder.ApplicationBuilder.Eventing.Subscribe<ResourceEndpointsAllocatedEvent>(resource, (_, _) =>
        {
            RetakeLastPosition();
            return Task.CompletedTask;
        });

        builder.ApplicationBuilder.Eventing.Subscribe<BeforeResourceStartedEvent>(resource, (_, _) =>
        {
            RetakeLastPosition();
            return Task.CompletedTask;
        });

        builder.ApplicationBuilder.Eventing.Subscribe<Publishing.BeforePublishEvent>((_, _) =>
        {
            // Retake after every lifecycle hook. A pipeline prerequisite repeats the manifest
            // retake after later subscribers to this same event have completed.
            RetakeLastPosition();
            VerifyTerminalConfigurationSeal(resource, guard);
            return Task.CompletedTask;
        });

        return guard;
    }

    /// <summary>
    /// Moves an annotation the resource already carries to the end of the collection, so it is the
    /// last of its kind when Aspire gathers it. The instance is preserved, so its cached result —
    /// and with it the guarantee of a single evaluation — is preserved too.
    /// </summary>
    private static void MoveToEnd(DocumentDBServerResource resource, IResourceAnnotation annotation)
    {
        if (!resource.Annotations.Remove(annotation))
        {
            return;
        }

        resource.Annotations.Add(annotation);
    }

    /// <summary>
    /// Puts the package's callbacks back at the end of their pipelines.
    /// </summary>
    /// <remarks>
    /// Called at every lifecycle phase, and again by any API that adds a callback of its own after
    /// the guard was installed, so the guard is last from the moment the model is written rather
    /// than only from the moment the application starts. The data-storage guard's environment
    /// callback is moved from here too: it has to be last in its own pipeline for the same reason
    /// and by the same phases, and publish raises no per-resource event, so this is the only place
    /// that can put it back after a lifecycle hook has appended one of its own.
    /// </remarks>
    private static void RetakeTerminalGuardPositions(
        DocumentDBServerResource resource,
        TerminalGuardAnnotation guard)
    {
        MoveToEnd(resource, guard.CommandLineCallback);
        MoveToEnd(resource, guard.RuntimeCheckpoint);

        if (resource.Annotations.OfType<DataStorageGuardAnnotation>().LastOrDefault() is { } storage)
        {
            MoveToEnd(resource, storage.Environment);
        }

        EstablishManifestCheckpoint(resource, guard.ManifestCheckpoint);
    }

    /// <summary>
    /// Puts the guard's manifest checkpoint in the position the manifest publisher reads — last —
    /// unless the resource is excluded from the manifest, in which case it is taken out again.
    /// </summary>
    /// <remarks>
    /// The publisher runs the <em>last</em> <see cref="ManifestPublishingCallbackAnnotation"/> and
    /// no other, so the checkpoint has to hold that position to run at all, and has to hand the
    /// writing on to whatever it displaced. A callback-less annotation is Aspire's
    /// <c>ExcludeFromManifest()</c>: the resource is not written at all, so there is no published
    /// configuration to check and the exclusion is left in place.
    /// </remarks>
    private static void EstablishManifestCheckpoint(
        IResource resource,
        ManifestPublishingCallbackAnnotation checkpoint)
    {
        var displaced = resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>()
            .LastOrDefault(annotation => !ReferenceEquals(annotation, checkpoint));

        resource.Annotations.Remove(checkpoint);

        if (displaced is not null && displaced.Callback is null)
        {
            return;
        }

        resource.Annotations.Add(checkpoint);
    }

    /// <summary>
    /// Records what the container's command depends on, at the moment the command-line callback
    /// produced the result Aspire will reuse for the rest of the run.
    /// </summary>
    private static TerminalConfigurationSeal CaptureTerminalConfigurationSeal(
        DocumentDBServerResource resource,
        TerminalCommandLineState state) =>
        new(
            [.. resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>()],
            [.. resource.Annotations.OfType<EnvironmentCallbackAnnotation>()],
            [.. resource.Annotations.OfType<ContainerRuntimeArgsCallbackAnnotation>()],
            resource.Entrypoint,
            resource.ShellExecution is true,
            ResolveEffectiveImage(resource),
            CaptureTerminalCommandSeal(resource, state));

    private static TerminalCommandSeal CaptureTerminalCommandSeal(
        DocumentDBServerResource resource,
        TerminalCommandLineState state)
    {
        var requirement = ResolveOpenTelemetryGatewayConfigurationRequirement(resource);

        if (state.WrapperScript is not { } script)
        {
            return new(requirement, null, null, false, null, false);
        }

        var args = state.Args;

        return new(
            requirement,
            script,
            args.Count > 0 ? args[0] as string : null,
            args.Count > 1 && ReferenceEquals(args[1], script),
            args.Count > 2 ? args[2] as string : null,
            args.Skip(3).OfType<string>().Any(argument =>
                string.Equals(argument, script, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Everything the two uncached checkpoints judge, in the order they judge it: the hard image
    /// floors first, then the configuration seal.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The floors are re-applied here because the events that report them are ordinary
    /// subscriptions: one registered after this package runs after them, and an image they cleared
    /// can be replaced before anything reads it. They are judged before the seal so an image that
    /// cannot work is reported with the recovery that applies to it rather than only as a change.
    /// </para>
    /// <para>
    /// This is what the container-runtime-arguments callback and the manifest publishing callback
    /// run, and nothing else does: those two are the moments a container is about to be created
    /// and a resource is actually being serialized.
    /// <see cref="ResourceBuilderExtensions.ExcludeFromManifest{T}"/> takes the second one out of
    /// the model, which is what keeps it the deliberate boundary — a resource that publishes
    /// nothing has no published image to judge.
    /// </para>
    /// </remarks>
    private static void VerifyTerminalCheckpoint(
        DocumentDBServerResource resource,
        TerminalGuardAnnotation guard)
    {
        if (DescribeIncompatibleImage(resource) is { } incompatible)
        {
            throw incompatible;
        }

        VerifyTerminalConfigurationSeal(resource, guard);
    }

    /// <summary>
    /// Fails the resource when anything the container's command depends on changed after the
    /// command-line callback produced the answer Aspire cached.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called from the two uncached checkpoints the integration owns — see
    /// <see cref="VerifyTerminalCheckpoint"/> — and from
    /// <see cref="Publishing.BeforePublishEvent"/>, which reports a stale configuration before the
    /// pipeline starts writing. Together they cover every supported way to change the model after
    /// the command line has been decided: appending or inserting a callback in either pipeline,
    /// re-pointing the entrypoint, and swapping the image, tag, digest or Dockerfile.
    /// </para>
    /// <para>
    /// Nothing is repaired. Re-running the wrapper is not an option — Aspire would keep the cached
    /// result anyway — and starting a container on an answer that has since been contradicted is
    /// the failure this exists to prevent.
    /// </para>
    /// <para>
    /// No value is reported, only what kind of thing changed: the callback that changed the model
    /// may well be the one carrying a secret.
    /// </para>
    /// </remarks>
    private static void VerifyTerminalConfigurationSeal(
        DocumentDBServerResource resource,
        TerminalGuardAnnotation guard)
    {
        EnsureTerminalCallbackRunsLast(resource, guard.CommandLineCallback, "command-line");
        EnsureTerminalCallbackRunsLast(resource, guard.RuntimeCheckpoint, "container-runtime-arguments");

        if (guard.Seal is { } seal)
        {
            if (!SameCallbacks(
                [.. resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>()],
                seal.CommandLineCallbacks))
            {
                throw StaleConfiguration(resource, "a command-line callback was added or removed");
            }

            if (!SameCallbacks(
                [.. resource.Annotations.OfType<EnvironmentCallbackAnnotation>()],
                seal.EnvironmentCallbacks))
            {
                throw StaleConfiguration(resource, "an environment callback was added or removed");
            }

            if (!SameCallbacks(
                [.. resource.Annotations.OfType<ContainerRuntimeArgsCallbackAnnotation>()],
                seal.RuntimeCallbacks))
            {
                throw StaleConfiguration(resource, "a container-runtime-argument callback was added or removed");
            }

            if (!string.Equals(resource.Entrypoint, seal.Entrypoint, StringComparison.Ordinal))
            {
                throw StaleConfiguration(resource, "its container entrypoint changed");
            }

            if (seal.Command.GatewayRequirement == GatewayConfigurationRequirement.Required &&
                (resource.ShellExecution is true) != seal.ShellExecutionEnabled)
            {
                ValidateOpenTelemetryShellExecution(resource);
                throw StaleConfiguration(
                    resource,
                    "whether Aspire shell-rewrites its container arguments changed");
            }

            if (!ResolveEffectiveImage(resource).Equals(seal.Image))
            {
                throw StaleConfiguration(resource, "the image it will run changed");
            }

            ValidateOpenTelemetryShellExecution(resource);
            VerifyTerminalCommandSeal(resource, seal.Command);
        }
        else
        {
            ValidateOpenTelemetryShellExecution(resource);
        }

        // The storage rules answer in the environment pipeline, which is gathered separately from
        // the command line and can be gathered on its own, so they record their own verdict and
        // are checked from the same two checkpoints rather than from a second set.
        VerifyDataStorageSeal(resource);
    }

    /// <summary>
    /// Re-checks the load-bearing fixed prefix in the immutable command result against the model
    /// that is about to be serialized.
    /// </summary>
    /// <remarks>
    /// Aspire freezes a callback result as an immutable list. Once callback membership is
    /// unchanged, the caller arguments cannot rewrite the recorded prefix behind this check, so
    /// only the fixed tokens and script need to be retained; caller values are neither stored nor
    /// resolved.
    /// </remarks>
    private static void VerifyTerminalCommandSeal(
        DocumentDBServerResource resource,
        TerminalCommandSeal command)
    {
        var requirement = ResolveOpenTelemetryGatewayConfigurationRequirement(resource);

        if (requirement != command.GatewayRequirement)
        {
            throw StaleConfiguration(
                resource,
                "whether its cached command needs the OpenTelemetry compatibility wrapper changed");
        }

        if (requirement != GatewayConfigurationRequirement.Required)
        {
            if (command.WrapperScript is not null)
            {
                throw StaleConfiguration(
                    resource,
                    "its cached command carries an OpenTelemetry compatibility wrapper that is no longer applicable");
            }

            return;
        }

        var configuration = resource.Annotations
            .OfType<OpenTelemetryGatewayConfigurationAnnotation>()
            .Single();
        var expectedScript = BuildOpenTelemetryGatewayConfigurationScript(resource, configuration);

        if (command.WrapperScript is null ||
            !string.Equals(command.ShellOption, GatewayConfigurationShellCommandOption, StringComparison.Ordinal) ||
            !command.ScriptIsSecondArgument ||
            !string.Equals(command.Delimiter, GatewayConfigurationShellArgumentZero, StringComparison.Ordinal) ||
            command.HasDuplicateWrapperScript ||
            !string.Equals(command.WrapperScript, expectedScript, StringComparison.Ordinal))
        {
            throw StaleConfiguration(
                resource,
                "its cached OpenTelemetry wrapper prefix, script or delimiter no longer matches the terminal command");
        }
    }

    /// <summary>
    /// Compares two recordings of one pipeline by membership rather than by order.
    /// </summary>
    /// <remarks>
    /// What the seal has to detect is a callback appearing or disappearing, because the app host
    /// evaluates each one at most once and then reuses the recorded result: a callback added after
    /// the recording runs unrecorded, and for arguments its result replaces the whole list. Order
    /// is deliberately not compared. This package moves its own callbacks to the end of their
    /// pipelines at every phase, so an order comparison would report the guard's own repositioning
    /// as a change; ordering is guaranteed instead by
    /// <see cref="EnsureTerminalCallbackRunsLast{TAnnotation}"/>, which puts this package last, and
    /// with it last the recorded result that Aspire keeps.
    /// </remarks>
    private static bool SameCallbacks<TAnnotation>(
        System.Collections.Immutable.ImmutableArray<TAnnotation> current,
        System.Collections.Immutable.ImmutableArray<TAnnotation> sealed_)
        where TAnnotation : class, IResourceAnnotation
    {
        if (current.Length != sealed_.Length)
        {
            return false;
        }

        // Identity, not equality: two annotations can be indistinguishable by value and still be
        // two separate recordings.
        var recorded = new HashSet<object>(sealed_, ReferenceEqualityComparer.Instance);

        return current.All(annotation => recorded.Contains(annotation));
    }

    private static InvalidOperationException StaleConfiguration(
        DocumentDBServerResource resource,
        string change) =>
        new(
            $"DocumentDB resource '{resource.Name}' was changed after its container command line " +
            $"had already been built: {change}. Aspire records each callback's result the first " +
            $"time it runs and reuses it for the rest of the run, so a configuration built before " +
            $"the change is the one the container would receive, and the checks that ran with it " +
            $"cannot be repeated. This usually comes from building the resource's configuration " +
            $"early — ExecutionConfigurationBuilder or GetArgumentValuesAsync from an " +
            $"IDistributedApplicationLifecycleHook or an event subscriber — and then changing the " +
            $"resource. The resource is failed instead of being started or published on a command " +
            $"line that was decided and then contradicted. Recovery: finish configuring the " +
            $"resource before anything reads its configuration, or make the change part of the " +
            $"application model (WithArgs(...), WithEnvironment(...), WithImageTag(...)) while it " +
            $"is being built.");

    /// <summary>
    /// Fails the resource when something appended a callback after the one this package owns.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every rule this package applies is about the configuration the container receives, and a
    /// callback that runs afterwards can prepend to it, clear it, or reorder it. The wrapper is
    /// the sharpest case: <c>/bin/bash</c> reads its command from the first arguments, so a single
    /// value inserted in front turns the whole wrapper into an operand and the container starts
    /// nothing.
    /// </para>
    /// <para>
    /// That is reported rather than tolerated, and no value appears in the message: the point is
    /// the shape of the pipeline, and the callback that ran last may well be carrying a secret.
    /// </para>
    /// </remarks>
    private static void EnsureTerminalCallbackRunsLast<TAnnotation>(
        DocumentDBServerResource resource,
        TAnnotation guardCallback,
        string pipeline)
        where TAnnotation : class, IResourceAnnotation
    {
        var last = resource.Annotations.OfType<TAnnotation>().LastOrDefault();
        if (ReferenceEquals(last, guardCallback))
        {
            return;
        }

        throw new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' has a later {pipeline} callback registered " +
            $"after the one this package owns, so the configuration it built is not the one the " +
            $"container would receive. That callback is installed while AddDocumentDB runs and " +
            $"moved back to the end of the pipeline by every DocumentDB configuration API and at " +
            $"every lifecycle phase the run offers, so a callback that is still behind it was " +
            $"either added after the last of those phases — from a subscriber registered after " +
            $"AddDocumentDB, or from an IDistributedApplicationLifecycleHook — or added with a raw " +
            $"Aspire API and then read before the application started, by a subscriber registered " +
            $"before AddDocumentDB. The resource is failed instead of being started on a " +
            $"configuration that was checked and then changed. Recovery: make that configuration " +
            $"part of the application model (WithArgs(...), WithEnvironment(...)) while it is being " +
            $"built, and register a subscriber that reads the resource's configuration after " +
            $"AddDocumentDB rather than before.");
    }

    /// <summary>
    /// Refuses Aspire's post-validation shell rewrite when the compatibility wrapper owns the
    /// command. DCP applies this switch after it gathers the verified arguments.
    /// </summary>
    private static void ValidateOpenTelemetryShellExecution(DocumentDBServerResource resource)
    {
        if (resource.ShellExecution is not true ||
            ResolveOpenTelemetryGatewayConfigurationRequirement(resource) !=
                GatewayConfigurationRequirement.Required)
        {
            return;
        }

        throw new InvalidOperationException(
            $"DocumentDB resource '{resource.Name}' enables ContainerResource.ShellExecution " +
            $"while the WithOpenTelemetryMetrics() compatibility wrapper is required. Aspire " +
            $"rewrites the already verified wrapper arguments into one joined '-c' command after " +
            $"the terminal check, so '/bin/bash' receives a nested shell command and DocumentDB " +
            $"does not start. Set ShellExecution to false or null, or drop " +
            $"WithOpenTelemetryMetrics() and configure telemetry from your own shell command.");
    }

    /// <summary>
    /// Verifies that the finished command line is exactly the one the gateway configuration
    /// wrapper needs, whenever the wrapper is required at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The wrapper is a <c>/bin/bash -c &lt;script&gt; -- &lt;image arguments&gt;</c> command line,
    /// and every part of that shape is load-bearing: bash reads the script from the value after
    /// <c>-c</c> and assigns the values after <c>--</c> to <c>$@</c>, which is what the script
    /// forwards to the image's own entrypoint. Anything in front of <c>-c</c> is a bash option or
    /// operand instead, a different script is a different container, and a second copy of the
    /// prefix would be handed to the image as an argument.
    /// </para>
    /// <para>
    /// The image is classified again here rather than trusted from the step that applied the
    /// wrapper, so an image, tag, digest or Dockerfile selected in between is judged on what the
    /// container will actually run.
    /// </para>
    /// <para>
    /// Nothing but the fixed tokens this package wrote is compared or reported. Caller arguments
    /// are counted, never read: one of them may be a parameter or an expression whose value is a
    /// secret, and resolving it here would both duplicate Aspire's own evaluation and risk putting
    /// it in an exception message.
    /// </para>
    /// </remarks>
    private static void ValidateOpenTelemetryGatewayCommand(
        DocumentDBServerResource resource,
        TerminalCommandLineState state)
    {
        ValidateOpenTelemetryShellExecution(resource);

        var required = ResolveOpenTelemetryGatewayConfigurationRequirement(resource) ==
            GatewayConfigurationRequirement.Required;

        if (!required)
        {
            if (state.WrapperScript is null)
            {
                return;
            }

            throw new InvalidOperationException(
                $"DocumentDB resource '{resource.Name}' stopped needing the " +
                $"WithOpenTelemetryMetrics() compatibility wrapper while its container command " +
                $"line was being built, after that wrapper had already been written into it. " +
                $"Select the image before configuring metrics.");
        }

        if (state.WrapperScript is not { } script)
        {
            throw new InvalidOperationException(
                $"DocumentDB resource '{resource.Name}' needs the WithOpenTelemetryMetrics() " +
                $"compatibility wrapper on its container command line, but the finished command " +
                $"line does not carry it. On DocumentDB " +
                $"v{FirstGatewayTelemetryConfigurationVersion} and later SetupConfiguration.json " +
                $"can override OTEL_* environment variables. Recovery: select the image before " +
                $"configuring metrics.");
        }

        if (!string.Equals(resource.Entrypoint, GatewayConfigurationShell, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"DocumentDB resource '{resource.Name}' finished building its container command " +
                $"line with the entrypoint set to '{resource.Entrypoint ?? "<image default>"}' " +
                $"instead of the '{GatewayConfigurationShell}' wrapper " +
                $"WithOpenTelemetryMetrics() installs. Those arguments mean nothing to any other " +
                $"entrypoint. Recovery: stop overriding the entrypoint of this resource - " +
                $"including from a BeforeStartEvent subscriber or lifecycle hook - or drop " +
                $"WithOpenTelemetryMetrics() and configure telemetry from your own entrypoint.");
        }

        var args = state.Args;

        var intact = args.Count >= 3
            && args[0] is string option
            && string.Equals(option, GatewayConfigurationShellCommandOption, StringComparison.Ordinal)
            && ReferenceEquals(args[1], script)
            && args[2] is string delimiter
            && string.Equals(delimiter, GatewayConfigurationShellArgumentZero, StringComparison.Ordinal);

        if (!intact)
        {
            throw new InvalidOperationException(
                $"DocumentDB resource '{resource.Name}' finished building a container command " +
                $"line that does not start with the " +
                $"'{GatewayConfigurationShellCommandOption} <script> " +
                $"{GatewayConfigurationShellArgumentZero}' prefix " +
                $"WithOpenTelemetryMetrics() installs; {args.Count} argument(s) were built. " +
                $"'{GatewayConfigurationShell}' reads its command from those first arguments, so " +
                $"anything placed in front of them, a cleared or reordered list, or a replaced " +
                $"script or '{GatewayConfigurationShellArgumentZero}' delimiter leaves a " +
                $"container that does not start DocumentDB. Recovery: add container arguments " +
                $"with WithArgs(...), which appends them after the wrapper, rather than by " +
                $"rewriting the argument list in place.");
        }

        for (var index = 3; index < args.Count; index++)
        {
            if (args[index] is string duplicate &&
                string.Equals(duplicate, script, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"DocumentDB resource '{resource.Name}' finished building a container " +
                    $"command line carrying the WithOpenTelemetryMetrics() wrapper script more " +
                    $"than once. Only the first copy is the command " +
                    $"'{GatewayConfigurationShell}' runs; the rest are passed to DocumentDB as " +
                    $"arguments. Recovery: configure metrics on this resource through " +
                    $"WithOpenTelemetryMetrics() alone, and do not copy its arguments.");
            }
        }
    }

    /// <summary>
    /// Classifies whether <paramref name="resource"/> needs the gateway configuration wrapper.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The affected range is open-ended from
    /// <see cref="FirstGatewayTelemetryConfigurationVersion"/>: the JSON-over-environment
    /// precedence arrived in that release and every later release keeps it. Tags outside the
    /// strict <c>pg{NN}-X.Y.Z</c> grammar and
    /// images other than the official one are exempt, so forks and custom images keep the stock
    /// behaviour. So is any resource built from the caller's own Dockerfile, whose image
    /// annotation describes the build at best and may name the official image exactly. Private
    /// mirrors of the official image are not exempt, because only the registry differs.
    /// </para>
    /// <para>
    /// A digest pin on the official image makes the version opaque - the runtime resolves the
    /// image from the digest and ignores the tag, so a tag left over from an earlier call says
    /// nothing about what will actually run. Guessing in either direction is silently wrong, so
    /// this throws instead.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The official image is pinned by digest while the metrics API is configured.
    /// </exception>
    private static GatewayConfigurationRequirement ResolveOpenTelemetryGatewayConfigurationRequirement(
        DocumentDBServerResource resource)
    {
        var configuration = resource.Annotations
            .OfType<OpenTelemetryGatewayConfigurationAnnotation>()
            .SingleOrDefault();

        if (configuration is null)
        {
            return GatewayConfigurationRequirement.NotConfigured;
        }

        var image = ResolveEffectiveImage(resource);

        // A caller-owned Dockerfile build lands here with the custom images: it is not the
        // official image however its annotations read, and every part of the wrapper - the
        // entrypoint script path, the packaged configuration layout, bash and jq - is a property
        // of the official image that this package has not established for a build it did not
        // produce. Stated as the complement so that every origin naming the curated repository -
        // including a digest pin, which has to reach the rejection below rather than be skipped -
        // falls through.
        if (image.Origin is DocumentDBImageOrigin.None
            or DocumentDBImageOrigin.DockerfileBuild
            or DocumentDBImageOrigin.CustomRepository)
        {
            return NotRequired(configuration, resource, image);
        }

        if (!string.IsNullOrEmpty(image.Digest))
        {
            throw new InvalidOperationException(
                $"DocumentDB resource '{resource.Name}' pins " +
                $"{DocumentDBContainerImageTags.Image} by digest '{image.Digest}', so its " +
                $"DocumentDB version cannot be determined and the tag " +
                $"'{image.Tag ?? "<none>"}' is not what the runtime resolves. " +
                $"WithOpenTelemetryMetrics() needs the version because DocumentDB " +
                $"v{FirstGatewayTelemetryConfigurationVersion} and later give " +
                $"SetupConfiguration.json precedence over the OTEL_* environment variables, and " +
                $"applying or skipping the compatibility wrapper on a guess is silently wrong " +
                $"either way. Recovery: select the image by tag instead of by digest, or drop " +
                $"WithOpenTelemetryMetrics() and configure telemetry inside the image the digest " +
                $"names.");
        }

        if (image.KnownVersion is not { } version)
        {
            return NotRequired(configuration, resource, image);
        }

        return version >= FirstGatewayTelemetryConfigurationVersion
            ? GatewayConfigurationRequirement.Required
            : NotRequired(configuration, resource, image);

        // The wrapper cannot be uninstalled once the entrypoint carries it: an image swapped in
        // after installation would leave /bin/bash with no arguments, which starts nothing.
        static GatewayConfigurationRequirement NotRequired(
            OpenTelemetryGatewayConfigurationAnnotation configuration,
            DocumentDBServerResource resource,
            DocumentDBEffectiveImage image)
        {
            if (configuration.EntrypointOwned)
            {
                var description = image.Origin == DocumentDBImageOrigin.DockerfileBuild
                    ? $"a Dockerfile build (annotated '{image.Tag ?? "<none>"}')"
                    : $"an image ('{image.Tag ?? "<none>"}')";

                throw new InvalidOperationException(
                    $"DocumentDB resource '{resource.Name}' changed to {description} that does " +
                    $"not need the WithOpenTelemetryMetrics() compatibility wrapper after that " +
                    $"wrapper had already taken over the container entrypoint. Select the image " +
                    $"before configuring metrics.");
            }

            return GatewayConfigurationRequirement.NotApplicable;
        }
    }


    /// <summary>
    /// Configures the PostgreSQL owner role used by the DocumentDB Local container.
    /// </summary>
    /// <remarks>
    /// The bundled PostgreSQL instance creates the default <c>documentdb</c> role. A custom value
    /// must name a role that already exists, such as the owner of an externally managed
    /// PostgreSQL instance. DocumentDB <c>0.116.0</c> and later abort explicitly while creating the
    /// DocumentDB admin user when the configured role does not exist. Earlier images also fail
    /// startup, but only later while waiting for the gateway to start.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="owner">The existing PostgreSQL role used for DocumentDB database operations.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    public static IResourceBuilder<DocumentDBServerResource> WithOwner(this IResourceBuilder<DocumentDBServerResource> builder, string owner)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(owner);

        return builder.WithDocumentDBEnvironment(context =>
        {
            context.EnvironmentVariables[OwnerEnvVarName] = owner;
        });
    }

    /// <summary>
    /// Enables TLS for the DocumentDB connection string. TLS is enabled by default
    /// because the DocumentDB Local container serves TLS on its gateway port using a
    /// self-signed certificate.
    /// Call <c>UseTls(false)</c> to disable TLS if connecting to a non-TLS endpoint.
    /// </summary>
    /// <remarks>
    /// From DocumentDB <c>0.114.0</c> the container's default <c>TLS_MODE=allowTLS</c> accepts
    /// both plain and TLS connections, so <c>UseTls(false)</c> works against the default image.
    /// Container images up to and including <c>0.113.0</c> rejected plain connections regardless
    /// of that setting. Set <c>.WithEnvironment("TLS_MODE", "requireTLS")</c> to make the
    /// container reject plain connections; combining that with <c>UseTls(false)</c> is
    /// self-contradictory and connections will fail. From <c>1.3.0</c> the entrypoint omits
    /// rejected option values from its diagnostics. Check <c>TLS_MODE</c> in the AppHost.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="useTls">Whether to enable TLS. Defaults to <see langword="true"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <example>
    /// <code>
    /// // Disable TLS for a non-TLS endpoint:
    /// var server = builder.AddDocumentDB("documentdb")
    ///                     .UseTls(false);
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> UseTls(this IResourceBuilder<DocumentDBServerResource> builder, bool useTls = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Resource.SetUseTls(useTls);
        return builder;
    }

    /// <summary>
    /// Allows insecure TLS connections by adding <c>tlsInsecure=true</c> to the connection string.
    /// This is enabled by default so the .NET MongoDB driver can connect to the self-signed
    /// certificate used by the DocumentDB Local container.
    /// Call <c>AllowInsecureTls(false)</c> to require valid certificates.
    /// </summary>
    /// <remarks>
    /// The extension uses <c>tlsInsecure=true</c> rather than <c>tlsAllowInvalidCertificates=true</c>
    /// because the .NET MongoDB driver does not fully honor <c>tlsAllowInvalidCertificates</c> for
    /// self-signed certificates and raises <c>UntrustedRoot</c> errors.
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="allowInsecureTls">Whether to allow insecure TLS. Defaults to <see langword="true"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <example>
    /// <code>
    /// // Require valid certificates (for example, production with real certs):
    /// var server = builder.AddDocumentDB("documentdb")
    ///                     .AllowInsecureTls(false);
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> AllowInsecureTls(this IResourceBuilder<DocumentDBServerResource> builder, bool allowInsecureTls = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Resource.SetAllowInsecureTls(allowInsecureTls);
        return builder;
    }

    /// <summary>
    /// Pins the DocumentDB version to a specific release known to this build of the package.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The selected version is combined with the currently selected
    /// <see cref="DocumentDBPostgresVersion"/> (default <see cref="DocumentDBPostgresVersion.Pg17"/>)
    /// to produce the container image tag <c>pgN-X.Y.Z</c>. Keep the same PostgreSQL major
    /// when upgrading a persisted volume. From <c>1.2.0</c> startup updates the DocumentDB
    /// extensions on that volume and the update is one way.
    /// </para>
    /// <para>
    /// <b>Precedence:</b> for the image tag, the most recent of <see cref="WithDocumentDBVersion"/>,
    /// <see cref="WithPostgresVersion"/>,
    /// <see cref="ContainerResourceBuilderExtensions.WithImage{T}(IResourceBuilder{T}, string, string?)"/>,
    /// and <see cref="ContainerResourceBuilderExtensions.WithImageTag{T}(IResourceBuilder{T}, string)"/>
    /// wins. They all converge on the same single <see cref="ContainerImageAnnotation"/>.
    /// </para>
    /// <para>
    /// This method updates only the image tag. A custom image name or registry configured with
    /// <see cref="ContainerResourceBuilderExtensions.WithImage{T}(IResourceBuilder{T}, string, string?)"/>
    /// or <see cref="ContainerResourceBuilderExtensions.WithImageRegistry{T}(IResourceBuilder{T}, string)"/>
    /// is preserved.
    /// </para>
    /// <para>
    /// To pin to a version not in <see cref="DocumentDBVersion"/> (for example, a brand-new
    /// upstream release this package has not yet been updated to know about), use
    /// <see cref="ContainerResourceBuilderExtensions.WithImageTag{T}(IResourceBuilder{T}, string)"/>
    /// directly with a tag like <c>"pg17-0.999.0"</c>.
    /// </para>
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="version">The DocumentDB version to use.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <example>
    /// <code>
    /// var server = builder.AddDocumentDB("documentdb")
    ///                     .WithDocumentDBVersion(DocumentDBVersion.V0_110_0);
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> WithDocumentDBVersion(
        this IResourceBuilder<DocumentDBServerResource> builder,
        DocumentDBVersion version)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Resource.SetVersion(version);
        return builder.WithImageTag(builder.Resource.ComputeImageTag());
    }

    /// <summary>
    /// Selects the PostgreSQL backend variant of the <c>documentdb-local</c> container image.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The selected variant is combined with the currently selected
    /// <see cref="DocumentDBVersion"/> (or <see cref="DocumentDBVersions.Latest"/> by default)
    /// to produce the container image tag <c>pgN-X.Y.Z</c>. From <c>1.3.0</c> the image refuses
    /// an existing cluster from another PostgreSQL major. To change majors, dump the data on
    /// the original major and restore it into a new volume.
    /// </para>
    /// <para>
    /// <b>Precedence:</b> see <see cref="WithDocumentDBVersion"/> — last call wins.
    /// </para>
    /// </remarks>
    /// <param name="builder">The resource builder for DocumentDB.</param>
    /// <param name="pgVersion">The PostgreSQL backend variant to use.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="pgVersion"/> is not a defined member of
    /// <see cref="DocumentDBPostgresVersion"/>. Use a free-form
    /// <see cref="ContainerResourceBuilderExtensions.WithImageTag{T}(IResourceBuilder{T}, string)"/>
    /// call to target an unsupported PG variant.
    /// </exception>
    /// <example>
    /// <code>
    /// var server = builder.AddDocumentDB("documentdb")
    ///                     .WithPostgresVersion(DocumentDBPostgresVersion.Pg16)
    ///                     .WithDocumentDBVersion(DocumentDBVersion.V0_110_0);
    /// // -&gt; image tag "pg16-0.110.0"
    /// </code>
    /// </example>
    public static IResourceBuilder<DocumentDBServerResource> WithPostgresVersion(
        this IResourceBuilder<DocumentDBServerResource> builder,
        DocumentDBPostgresVersion pgVersion)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (!Enum.IsDefined(pgVersion))
        {
            throw new ArgumentOutOfRangeException(
                nameof(pgVersion),
                pgVersion,
                $"Unsupported PostgreSQL backend variant '{pgVersion}'. " +
                $"Use one of {nameof(DocumentDBPostgresVersion.Pg15)}, " +
                $"{nameof(DocumentDBPostgresVersion.Pg16)}, " +
                $"{nameof(DocumentDBPostgresVersion.Pg17)}, or " +
                $"{nameof(DocumentDBPostgresVersion.Pg18)}, or fall back to a free-form " +
                $"WithImageTag(...) for unsupported variants.");
        }

        builder.Resource.SetPgVersion(pgVersion);
        return builder.WithImageTag(builder.Resource.ComputeImageTag());
    }

    private static string GetMountedFilePath(string source, string paramName, string prefix)
    {
        var fileName = Path.GetFileName(source);

        if (string.IsNullOrEmpty(fileName))
        {
            throw new ArgumentException("The path must include a file name.", paramName);
        }

        return $"/{prefix}{fileName}";
    }
}
