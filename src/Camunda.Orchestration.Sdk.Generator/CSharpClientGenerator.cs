using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;

namespace Camunda.Orchestration.Sdk.Generator;

/// <summary>
/// Generates C# model classes and client methods from a bundled OpenAPI spec.
/// Mirrors the JS SDK's generate-class-methods.ts pipeline.
/// </summary>
internal static partial class CSharpClientGenerator
{
    /// <summary>File name of the append-only enum value ledger, written into the output directory.</summary>
    internal const string EnumLedgerFileName = "enum-values.json";

    /// <summary>
    /// Generate C# source files from the bundled OpenAPI spec.
    /// </summary>
    /// <param name="requireOperationMetadata">
    /// When true, fail if any spec operation has no entry in the metadata. The CLI sets
    /// this so a spec paired with mismatched metadata (e.g. a spec override with the
    /// repository's metadata) is rejected instead of silently dropping metadata-derived
    /// behaviour such as default-tenant injection.
    /// </param>
    public static void Generate(string specPath, string metadataPath, string outputDir, bool requireOperationMetadata = false)
    {
        Console.WriteLine($"[generator] Reading spec from {specPath}");
        Console.WriteLine($"[generator] Reading metadata from {metadataPath}");

        var specJson = File.ReadAllText(specPath);
        VersionOptionalProperties = ComputeVersionOptionalProperties(specJson);
        using var fileStream = PreserveTypelessNullable(specJson);
        var readResult = OpenApiModelFactory.LoadAsync(fileStream, OpenApiConstants.Json, new OpenApiReaderSettings()).GetAwaiter().GetResult();
        var doc = readResult.Document
            ?? throw new InvalidOperationException($"[generator] Failed to load OpenAPI document from {specPath}");

        if (readResult.Diagnostic?.Errors is { Count: > 0 } errors)
        {
            foreach (var error in errors)
                Console.Error.WriteLine($"[generator] OpenAPI error: {error.Message}");
        }

        var metadata = SpecMetadata.Load(metadataPath);
        Console.WriteLine($"[generator] Metadata: {metadata.Operations.Count} operations, {metadata.SemanticKeys.Count} semantic keys");
        if (requireOperationMetadata)
            EnsureMetadataCoversSpec(doc, metadata, specPath, metadataPath);

        Directory.CreateDirectory(outputDir);

        // Stable enum member values (append-only ledger kept next to the generated output).
        var enumLedgerPath = Path.Combine(outputDir, EnumLedgerFileName);
        var enumLedger = EnumValueLedger.Load(enumLedgerPath);

        // Load operation → example map (optional — generation succeeds without it)
        var examplesDir = Path.GetFullPath(Path.Combine(outputDir, "..", "..", "..", "examples"));
        var operationExamples = LoadOperationExamples(examplesDir);
        if (operationExamples.Count > 0)
            Console.WriteLine($"[generator] Loaded {operationExamples.Count} operation examples");

        // Collect operations first — this also discovers inline schemas
        var inlineSchemas = new Dictionary<string, IOpenApiSchema>();
        var operations = CollectOperations(doc, metadata, inlineSchemas);

        // Build set of schema names used as request bodies (ITenantIdSettable only applies to these)
        var requestSchemaNames = BuildRequestSchemaNames(doc, operations);

        // Generate models (component schemas + inline schemas)
        var modelsCode = GenerateModels(doc, metadata, inlineSchemas, requestSchemaNames, enumLedger);
        var modelsPath = Path.Combine(outputDir, "Models.Generated.cs");
        SafeEmit.ScanGeneratedSource(modelsPath, modelsCode);
        File.WriteAllText(modelsPath, modelsCode);
        enumLedger.Save(enumLedgerPath);
        Console.WriteLine($"[generator] Generated Models.Generated.cs ({doc.Components?.Schemas?.Count ?? 0} component schemas, {inlineSchemas.Count} inline schemas)");

        // Generate client methods
        var clientCode = GenerateClientMethods(operations, operationExamples);
        var clientPath = Path.Combine(outputDir, "CamundaClient.Generated.cs");
        SafeEmit.ScanGeneratedSource(clientPath, clientCode);
        File.WriteAllText(clientPath, clientCode);
        Console.WriteLine($"[generator] Generated CamundaClient.Generated.cs ({operations.Count} operations)");

        // Generate spec hash constant — fail fast if missing or invalid
        if (string.IsNullOrWhiteSpace(metadata.SpecHash) ||
            !Regex.IsMatch(metadata.SpecHash, @"^sha256:[0-9a-fA-F]{64}$"))
        {
            throw new InvalidOperationException(
                $"[generator] specHash is missing or invalid (expected sha256:<64 hex chars>): \"{metadata.SpecHash}\"");
        }

        var specHashCode = GenerateSpecHash(metadata.SpecHash);
        var specHashPath = Path.Combine(outputDir, "SpecHash.Generated.cs");
        SafeEmit.ScanGeneratedSource(specHashPath, specHashCode);
        File.WriteAllText(specHashPath, specHashCode);
        Console.WriteLine($"[generator] Generated SpecHash.Generated.cs (specHash: {metadata.SpecHash})");

        // Derive the x-present-when couplings from the raw spec JSON (Microsoft.OpenApi does
        // not surface arbitrary x-* vendor extensions first-class). The runtime enforces this
        // table rather than a relationship hardcoded from memory.
        var couplings = PresentWhenDerivation.Derive(File.ReadAllText(specPath));
        var presentWhenCode = PresentWhenDerivation.Render(couplings);
        var presentWhenPath = Path.Combine(outputDir, "PresentWhen.Generated.cs");
        SafeEmit.ScanGeneratedSource(presentWhenPath, presentWhenCode);
        File.WriteAllText(presentWhenPath, presentWhenCode);
        Console.WriteLine($"[generator] Generated PresentWhen.Generated.cs ({couplings.Count} coupling(s))");
    }

    /// <summary>
    /// Reject a spec/metadata pair where the metadata lacks an entry for a spec operation.
    /// Every metadata-derived flag defaults to false for a missing entry, so a mismatch
    /// would otherwise generate silently wrong code.
    /// </summary>
    internal static void EnsureMetadataCoversSpec(OpenApiDocument doc, SpecMetadata metadata, string specPath, string metadataPath)
    {
        var missing = doc.Paths
            .SelectMany(p => p.Value.Operations ?? new Dictionary<HttpMethod, OpenApiOperation>())
            .Select(o => o.Value.OperationId)
            .Where(id => !string.IsNullOrEmpty(id) && metadata.GetOperation(id!) == null)
            .Distinct()
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"[generator] Spec metadata {metadataPath} does not match spec {specPath}: "
                + $"no metadata for operation(s) {string.Join(", ", missing)}. "
                + "Pass the spec-metadata.json produced alongside this spec (CAMUNDA_SDK_METADATA_PATH or second argument).");
    }

    private static List<OperationMeta> CollectOperations(OpenApiDocument doc, SpecMetadata metadata, Dictionary<string, IOpenApiSchema> inlineSchemas)
    {
        var ops = new List<OperationMeta>();
        var (oneOfParents, _, _) = BuildOneOfMaps(doc);

        foreach (var (path, pathItem) in doc.Paths)
        {
            if (pathItem.Operations is not { } pathOps)
                continue;
            foreach (var (verb, op) in pathOps)
            {
                if (string.IsNullOrEmpty(op.OperationId))
                    continue;

                var opId = SanitizeOperationId(op.OperationId);
                var parameters = op.Parameters ?? (IList<IOpenApiParameter>)Array.Empty<IOpenApiParameter>();
                var pathParams = parameters
                    .Where(p => p.In == ParameterLocation.Path)
                    .Select(p => new ParamMeta(RequireParameterName(p, op.OperationId), MapType(p.Schema), true))
                    .ToList();
                var queryParams = parameters
                    .Where(p => p.In == ParameterLocation.Query)
                    .OrderByDescending(p => p.Required)
                    .Select(p => new ParamMeta(RequireParameterName(p, op.OperationId), MapType(p.Schema), p.Required))
                    .ToList();

                // A body exists when the request declares JSON or multipart
                // content. A JSON media type *without* a schema still counts:
                // the spec is declaring an (untyped) body, which the JS SDK
                // types as `body?: unknown` and sends `{}` for when omitted
                // (issue #469).
                var hasBody = op.RequestBody?.Content?.Any(c =>
                    c.Key.Contains("json", StringComparison.OrdinalIgnoreCase) ||
                    c.Key.Contains("multipart", StringComparison.OrdinalIgnoreCase)) == true;

                // True when no JSON media type carries a schema — the body is
                // untyped (e.g. cancelBatchOperation). It is emitted as a
                // required `object` overload plus a no-body overload (which
                // sends `{}` on the wire); see GenerateMethod.
                var hasSchemalessBody = op.RequestBody?.Content is { } schemalessContent
                    && schemalessContent.Any(c => c.Key.Contains("json", StringComparison.OrdinalIgnoreCase))
                    && schemalessContent.All(c =>
                        !c.Key.Contains("json", StringComparison.OrdinalIgnoreCase) || c.Value.Schema == null);

                var bodySchemaRef = hasBody && !hasSchemalessBody ? GetBodySchemaRef(op) : null;
                var responseSchemaRef = GetResponseSchemaRef(doc, op);

                // Use pre-computed metadata for behavioral flags
                var metaEntry = metadata.GetOperation(op.OperationId);
                var isEventual = metaEntry?.EventuallyConsistent ?? false;
                var isMultipart = op.RequestBody?.Content?.Any(c =>
                    c.Key.Contains("multipart", StringComparison.OrdinalIgnoreCase)) == true;

                var bodyTypeName = hasSchemalessBody
                    ? "object"
                    : bodySchemaRef ?? (hasBody ? opId + "Request" : null);
                var responseTypeName = responseSchemaRef ?? "object"; // null only for void (no-content) responses

                // Collect inline request body schema (no $ref → needs a generated class)
                if (hasBody && bodySchemaRef == null && !isMultipart && bodyTypeName != null)
                {
                    var inlineBodySchema = GetInlineBodySchema(op);
                    if (inlineBodySchema != null)
                    {
                        // For inline oneOf bodies, try to find a matching component oneOf schema
                        if (inlineBodySchema.OneOf is { Count: > 0 })
                        {
                            var matchingComponent = FindMatchingOneOfComponent(doc, inlineBodySchema, oneOfParents);
                            if (matchingComponent != null)
                            {
                                bodyTypeName = matchingComponent;
                                // Don't add inline schema — use the component schema instead
                            }
                            else if (!ComponentSchemaExists(doc, bodyTypeName))
                            {
                                inlineSchemas.TryAdd(bodyTypeName, inlineBodySchema);
                            }
                        }
                        else if (!ComponentSchemaExists(doc, bodyTypeName))
                        {
                            inlineSchemas.TryAdd(bodyTypeName, inlineBodySchema);
                        }
                    }
                }

                // Collect inline response schema (no $ref → needs a generated class)
                if (responseSchemaRef != null && !ComponentSchemaExists(doc, responseSchemaRef))
                {
                    var inlineRespSchema = GetInlineResponseSchema(op);
                    if (inlineRespSchema != null)
                        inlineSchemas.TryAdd(responseSchemaRef, inlineRespSchema);
                }

                // Default-tenant eligibility comes from the bundler's spec
                // metadata (camunda-schema-bundler >= 2.5.0, issue #566):
                // optionalTenantIdInBodyVariants lists every body shape (union
                // variant, or the body itself, following allOf) with an optional
                // tenantId — any-variant semantics, because the emitted injection
                // is a runtime `body is ITenantIdSettable` check (issues #469,
                // #564). optionalTenantIdInBody still covers the multipart body
                // (createDeployment), which has no named schema variant.
                var hasOptionalTenantIdsInBody = metaEntry?.OptionalTenantIdsInBody ?? false;
                var hasOptionalTenantIdInBody = (metaEntry?.OptionalTenantIdInBody ?? false)
                    || (metaEntry?.OptionalTenantIdInBodyVariants?.Count ?? 0) > 0;
                if (hasBody && !isMultipart)
                {
                    var bodySchema = ResolveRequestBodySchema(doc, op);
                    if (bodySchema != null)
                    {
                        // Align injection eligibility with model-generation support.
                        // The emitted `body is ITenantIdSettable` /
                        // `body is ITenantIdsSettable` pattern check only compiles when
                        // the static body type can actually satisfy the interface at
                        // runtime: either the body type is a oneOf union base
                        // (generated abstract, with derived variants that carry the
                        // interface) or it is a concrete type that carries the
                        // interface itself. For an anyOf union or an unmatched inline
                        // oneOf, model generation emits a *sealed* class; whether that
                        // class carries the interface depends on the body's OWN
                        // properties (a union base has none), so the own-property
                        // detectors are the supportability signal. When neither holds,
                        // the pattern check is a CS8121 compile error — suppress the
                        // injection for those shapes (issue #565 review).
                        //
                        // Both gates use the own-property form (GetOptionalTenantIdInfo
                        // / HasOptionalTenantIdsArrayDirect), NOT the variant-descending
                        // GetOptionalTenantIdsInfo: the latter would qualify an anyOf
                        // base whose variants agree on tenantIds, but model generation
                        // then emits ITenantIdsSettable on a base that has no TenantIds
                        // property, producing a SetDefaultTenantIds method that does
                        // not compile. Gating on the own-property shape keeps the
                        // injection off that unsupported path.
                        var isOneOfBase = bodyTypeName != null && oneOfParents.ContainsKey(bodyTypeName);
                        if (hasOptionalTenantIdInBody
                            && !isOneOfBase
                            && GetOptionalTenantIdInfo(bodySchema, doc) == null)
                        {
                            hasOptionalTenantIdInBody = false;
                        }
                        if (hasOptionalTenantIdsInBody
                            && !isOneOfBase
                            && !HasOptionalTenantIdsArrayDirect(bodySchema, doc))
                        {
                            hasOptionalTenantIdsInBody = false;
                        }
                    }
                }

                ops.Add(new OperationMeta
                {
                    OperationId = opId,
                    OriginalOperationId = op.OperationId,
                    Verb = verb,
                    Path = path,
                    PathParams = pathParams,
                    QueryParams = queryParams,
                    HasBody = hasBody,
                    IsMultipart = isMultipart,
                    BodyTypeName = bodyTypeName,
                    IsBodyOptional = op.RequestBody?.Required == false,
                    HasSchemalessBody = hasSchemalessBody,
                    ResponseTypeName = responseTypeName,
                    IsVoidResponse = responseSchemaRef == null && GetSuccessStatusCode(op) is 204 or 202,
                    IsEventuallyConsistent = isEventual,
                    HasOptionalTenantIdInBody = hasOptionalTenantIdInBody,
                    HasOptionalTenantIdsInBody = hasOptionalTenantIdsInBody,
                    Summary = op.Summary,
                    Description = op.Description,
                    Tags = op.Tags?.Select(t => t.Name ?? string.Empty).ToList() ?? [],
                    IsExemptFromBackpressure = IsExempt(opId),
                    IsBinaryResponse = responseTypeName == "byte[]",
                    UsesRootServer = UsesRootServer(doc, pathItem, op),
                });
            }
        }

        ops.Sort((a, b) => string.Compare(a.OperationId, b.OperationId, StringComparison.Ordinal));
        return ops;
    }

    private static string? GetBodySchemaRef(OpenApiOperation op)
    {
        var content = op.RequestBody?.Content;
        if (content == null)
            return null;

        foreach (var (_, mediaType) in content)
        {
            if (GetRefId(mediaType.Schema) != null)
                return SanitizeTypeName(GetRefId(mediaType.Schema)!);
            // For multipart, we generate a special type
        }
        return null;
    }

    internal static string? GetResponseSchemaRef(OpenApiDocument doc, OpenApiOperation op)
    {
        if (op.Responses == null)
            return null;
        foreach (var (code, response) in op.Responses)
        {
            if (!code.StartsWith('2'))
                continue;
            if (response.Content == null || response.Content.Count == 0)
                return null;

            foreach (var (contentType, mediaType) in response.Content)
            {
                // Binary (octet-stream) responses return byte[]
                if (contentType.Contains("octet-stream", StringComparison.OrdinalIgnoreCase))
                    return "byte[]";

                // Resolve $ref before checking format so that referenced
                // schemas with format: binary are detected correctly.
                var schema = mediaType.Schema;
                // Nested inline object schemas without a component would collapse to
                // `object` inside the container (e.g. List<object>); reject them on
                // every path, including through array components and allOf wrappers.
                if (HasUntypedInlineObject(schema, doc, isRoot: true))
                    throw new InvalidOperationException(
                        $"[generator] Response schema for operation '{op.OperationId}' (status {code}) "
                        + "contains an inline object schema with properties that has no component type.");
                var refId = GetRefId(schema);
                if (refId != null
                    && doc.Components?.Schemas != null
                    && doc.Components.Schemas.TryGetValue(refId, out var resolved))
                {
                    if (resolved.Format == "binary")
                        return "byte[]";
                    // Array components are not emitted as types (GenerateModels skips
                    // them); MapType expands them into nested List<...>.
                    return MapType(schema, doc);
                }

                if (schema?.Format == "binary")
                    return "byte[]";

                // Only create an inline class when the schema has actual properties.
                // Bare {type: object} with no properties maps to 'object' via MapPrimitiveType.
                if (schema?.Properties?.Count > 0)
                    return SanitizeOperationId(op.OperationId!) + "Response";

                // Root-level array of a referenced component (issue #356).
                if (SchemaTypeName(schema) == "array" && schema!.Items is { } items)
                {
                    // MapType expands array-valued component refs into nested lists,
                    // since array components are never emitted as types.
                    if (GetRefId(items) != null)
                        return $"List<{MapType(items, doc)}>";
                }

                // Non-JSON scalar payloads (text/xml, text/plain) are returned verbatim.
                if (!contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
                    && (contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
                        || contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
                    return "string";

                // Any other shape with a concrete C# mapping (e.g. free-form
                // `additionalProperties` objects → Dictionary<string, object>).
                if (schema != null)
                {
                    var mapped = MapType(schema, doc);
                    if (mapped != "object")
                        return mapped;

                    // A free-form JSON object body (`type: object`, optionally with
                    // `additionalProperties: true`) is a string-keyed map.
                    if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
                        && SchemaTypeName(schema) == "object"
                        && schema.AdditionalPropertiesAllowed)
                        return "Dictionary<string, object>";
                }
            }

            // A 2xx response declares a body we could not type. Fail the build
            // rather than silently degrading the public method to Task<object>.
            throw new InvalidOperationException(
                $"[generator] Unrecognised 2xx response schema shape for operation '{op.OperationId}' "
                + $"(status {code}, content types: {string.Join(", ", response.Content.Keys)}). "
                + "Teach GetResponseSchemaRef to map it to a concrete type.");
        }
        return null;
    }

    /// <summary>
    /// True when a container schema nests an inline (non-<c>$ref</c>) object schema
    /// with declared properties, which would otherwise map to an untyped <c>object</c>.
    /// </summary>
    internal static bool HasUntypedInlineObject(IOpenApiSchema? schema, OpenApiDocument? doc = null, bool isRoot = false)
        => HasUntypedInlineObject(schema, doc, isRoot, new HashSet<string>(StringComparer.Ordinal));

    private static bool HasUntypedInlineObject(IOpenApiSchema? schema, OpenApiDocument? doc, bool isRoot, HashSet<string> visited)
    {
        if (schema == null)
            return false;
        var refId = GetRefId(schema);
        if (refId != null)
        {
            // Object components are emitted as types; array components are expanded
            // inline by MapType, so their items must be validated too.
            if (doc?.Components?.Schemas != null
                && visited.Add(refId)
                && doc.Components.Schemas.TryGetValue(refId, out var resolved)
                && SchemaTypeName(resolved) == "array")
                return HasUntypedInlineObject(resolved.Items, doc, false, visited);
            return false;
        }
        // allOf: [$ref] wrapper (MapType maps it to the referenced fragment).
        if (schema.AllOf is { Count: > 0 } && SchemaTypeName(schema) == null)
        {
            var fragment = schema.AllOf.FirstOrDefault(a => GetRefId(a) != null);
            if (fragment != null)
                return HasUntypedInlineObject(fragment, doc, isRoot, visited);
        }
        if (!isRoot && schema.Properties?.Count > 0)
            return true;
        return HasUntypedInlineObject(schema.Items, doc, false, visited)
            || HasUntypedInlineObject(schema.AdditionalProperties, doc, false, visited);
    }

    private static IOpenApiSchema? GetInlineBodySchema(OpenApiOperation op)
    {
        var content = op.RequestBody?.Content;
        if (content == null)
            return null;
        foreach (var (ct, mediaType) in content)
        {
            if (!ct.Contains("json", StringComparison.OrdinalIgnoreCase))
                continue;
            if (GetRefId(mediaType.Schema) == null)
                return mediaType.Schema;
        }
        return null;
    }

    /// <summary>
    /// Returns the JSON request body schema for an operation, resolving a
    /// component <c>$ref</c> against the document. Returns the inline schema
    /// when no <c>$ref</c> is present.
    /// </summary>
    private static IOpenApiSchema? ResolveRequestBodySchema(OpenApiDocument doc, OpenApiOperation op)
    {
        var content = op.RequestBody?.Content;
        if (content == null)
            return null;
        foreach (var (ct, mediaType) in content)
        {
            if (!ct.Contains("json", StringComparison.OrdinalIgnoreCase))
                continue;
            if (mediaType.Schema == null)
                continue;
            if (GetRefId(mediaType.Schema) != null
                && doc.Components?.Schemas != null
                && doc.Components.Schemas.TryGetValue(GetRefId(mediaType.Schema)!, out var resolved))
                return resolved;
            return mediaType.Schema;
        }
        return null;
    }

    private static bool HasOptionalTenantIdsArrayDirect(IOpenApiSchema schema, OpenApiDocument? doc = null)
    {
        var properties = new Dictionary<string, IOpenApiSchema>(
            schema.Properties ?? new Dictionary<string, IOpenApiSchema>());
        var required = new HashSet<string>(
            schema.Required ?? new HashSet<string>());
        // Resolve and flatten allOf transitively — a schema that composes
        // `tenantIds` through a nested allOf chain would otherwise be missed.
        FlattenAllOf(schema, doc, properties, required);
        if (!properties.TryGetValue("tenantIds", out var tenantIdsProp))
            return false;
        if (required.Contains("tenantIds"))
            return false;
        return SchemaTypeName(tenantIdsProp) == "array";
    }

    private static IOpenApiSchema? GetInlineResponseSchema(OpenApiOperation op)
    {
        if (op.Responses == null)
            return null;
        foreach (var (code, response) in op.Responses)
        {
            if (!code.StartsWith('2'))
                continue;
            if (response.Content == null)
                continue;
            foreach (var (_, mediaType) in response.Content)
            {
                if (GetRefId(mediaType.Schema) == null && mediaType.Schema?.Properties?.Count > 0)
                    return mediaType.Schema;
            }
        }
        return null;
    }

    private static int? GetSuccessStatusCode(OpenApiOperation op)
    {
        if (op.Responses == null)
            return null;
        foreach (var (code, _) in op.Responses)
        {
            if (int.TryParse(code, out var val) && val is >= 200 and < 300)
                return val;
        }
        return null;
    }

    private static bool IsExempt(string opId) =>
        opId is "CompleteJob" or "FailJob" or "ThrowJobError" or "CompleteUserTask";

    /// <summary>
    /// Returns true when the operation is served on the bare root — i.e. its effective
    /// `servers` entry drops the document server's base path. The upstream spec serves the
    /// cluster-admin operations (`/cluster/v2/...`) on the bare root by overriding the
    /// path-item `servers` with `{schema}://{host}:{port}` (no `/v2` suffix) against a
    /// document server of `{schema}://{host}:{port}/v2`. The bundler propagates those
    /// path-item (and any operation-level) `servers` into the bundled document, so this is
    /// derived from the effective server metadata rather than the path name: resolve the
    /// effective server by precedence (operation &gt; path-item &gt; document) and compare its
    /// base path against the document server's. This tracks the spec's routing contract even
    /// if the path keys or override scope change. See
    /// https://github.com/camunda/orchestration-cluster-api-csharp/issues/470.
    /// </summary>
    private static bool UsesRootServer(OpenApiDocument doc, IOpenApiPathItem pathItem, OpenApiOperation op)
    {
        var documentServer = doc.Servers?.FirstOrDefault();
        if (string.IsNullOrEmpty(documentServer?.Url))
            return false;

        var effectiveServer =
            op.Servers?.FirstOrDefault()
            ?? pathItem.Servers?.FirstOrDefault()
            ?? documentServer;

        return !string.Equals(
            ServerTemplatePath(effectiveServer.Url),
            ServerTemplatePath(documentServer.Url),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Extracts the path component from a (possibly `{variable}`-templated) server URL, so the
    /// base path can be compared independently of scheme/host/port/variables. For example
    /// `{schema}://{host}:{port}/v2` → `/v2` and `{schema}://{host}:{port}` → "" (bare root).
    /// A trailing slash is ignored so `/v2` and `/v2/` compare equal.
    /// </summary>
    private static string ServerTemplatePath(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return string.Empty;

        var schemeIdx = url.IndexOf("://", StringComparison.Ordinal);
        var authorityStart = schemeIdx >= 0 ? schemeIdx + 3 : 0;
        var pathStart = url.IndexOf('/', authorityStart);
        var path = pathStart >= 0 ? url[pathStart..] : string.Empty;
        return path.TrimEnd('/');
    }

    /// <summary>
    /// Check if a type name corresponds to an existing component schema
    /// (accounting for SanitizeTypeName transformation).
    /// </summary>
    private static bool ComponentSchemaExists(OpenApiDocument doc, string sanitizedTypeName)
    {
        if (doc.Components?.Schemas == null)
            return false;
        return doc.Components.Schemas.Keys.Any(k => SanitizeTypeName(k) == sanitizedTypeName);
    }

    /// <summary>
    /// Build maps of oneOf parent→variant relationships for component schemas.
    /// Only includes schemas where ALL oneOf entries are $refs to non-primitive types.
    /// Also collects discriminator info (property name + value mapping) for schemas that declare one.
    /// </summary>
    private static (Dictionary<string, List<string>> oneOfParents, Dictionary<string, string> variantToParent, Dictionary<string, (string PropertyName, Dictionary<string, string> ValueToVariant)> discriminators) BuildOneOfMaps(OpenApiDocument doc)
    {
        var oneOfParents = new Dictionary<string, List<string>>();
        var variantToParent = new Dictionary<string, string>();
        var discriminators = new Dictionary<string, (string PropertyName, Dictionary<string, string> ValueToVariant)>();

        if (doc.Components?.Schemas == null)
            return (oneOfParents, variantToParent, discriminators);

        foreach (var (name, schema) in doc.Components.Schemas)
        {
            if (schema.OneOf is not { Count: > 0 })
                continue;

            // Check: all variants must be $refs to schemas that generate as classes (not primitives)
            var allRefsToClasses = schema.OneOf.All(v =>
                GetRefId(v) != null &&
                doc.Components.Schemas.TryGetValue(GetRefId(v)!, out var refSchema) &&
                !IsPrimitiveSchemaResolved(refSchema, doc));

            if (!allRefsToClasses)
                continue;

            var parentName = SanitizeTypeName(name);
            var variants = schema.OneOf
                .Where(v => GetRefId(v) != null)
                .Select(v => SanitizeTypeName(GetRefId(v)!))
                .ToList();

            oneOfParents[parentName] = variants;
            foreach (var v in variants)
                variantToParent.TryAdd(v, parentName);

            // Collect discriminator mapping if present
            if (schema.Discriminator is { PropertyName: { Length: > 0 } } disc && disc.Mapping?.Count > 0)
            {
                var valueToVariant = new Dictionary<string, string>();
                foreach (var (discValue, mappingRef) in disc.Mapping)
                {
                    var schemaName = mappingRef?.Reference?.Id;
                    if (schemaName != null)
                        valueToVariant[discValue] = SanitizeTypeName(schemaName);
                }
                discriminators[parentName] = (disc.PropertyName, valueToVariant);
            }
        }

        return (oneOfParents, variantToParent, discriminators);
    }

    /// <summary>
    /// A discriminator mapping may send several values to one schema, but
    /// <c>[JsonDerivedType]</c> registers a type under one value only. The schema's own
    /// class keeps its first value; every further value gets a sealed subclass of it,
    /// registered under that value, so reading any value yields an instance of the
    /// schema's class and writing it emits the value it was read with.
    /// The subclass is named after the union with the value in place of its last word
    /// (<c>ClusterRestoreOperation</c> + <c>SchemaInitializationOperation</c> →
    /// <c>ClusterRestoreSchemaInitializationOperation</c>); on a clash with any other
    /// generated type (component schemas, inline enums, inline body classes) it falls
    /// back to the schema's class name followed by the value.
    /// </summary>
    private static Dictionary<string, List<(string Value, string Variant, string ClassName)>> ComputeExtraValueSubclasses(
        OpenApiDocument doc,
        Dictionary<string, (string PropertyName, Dictionary<string, string> ValueToVariant)> discriminators,
        IEnumerable<string> otherGeneratedTypeNames)
    {
        var taken = new HashSet<string>(
            (doc.Components?.Schemas?.Keys ?? Enumerable.Empty<string>()).Select(SanitizeTypeName),
            StringComparer.Ordinal);
        taken.UnionWith(otherGeneratedTypeNames);
        var result = new Dictionary<string, List<(string Value, string Variant, string ClassName)>>(StringComparer.Ordinal);
        foreach (var (parent, (_, valueToVariant)) in discriminators.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            var lastWord = Regex.Match(parent, "[A-Z][a-z0-9]*$").Value;
            var prefix = parent[..^lastWord.Length];
            var seenVariants = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (value, variant) in valueToVariant)
            {
                if (seenVariants.Add(variant))
                    continue;
                var pascalValue = ToPascalCase(value);
                var candidates = new[]
                {
                    pascalValue.EndsWith(lastWord, StringComparison.Ordinal)
                        ? prefix + pascalValue
                        : prefix + pascalValue + lastWord,
                    variant + pascalValue,
                };
                var className = candidates.FirstOrDefault(c => SafeEmit.SafeCSharpIdentifier(c) == c && !taken.Contains(c))
                    ?? throw new InvalidOperationException(
                        $"No free class name for discriminator value '{value}' of {parent} (tried {string.Join(", ", candidates)}).");
                taken.Add(className);
                if (!result.TryGetValue(parent, out var list))
                    result[parent] = list = [];
                list.Add((value, variant, className));
            }
        }
        return result;
    }

    /// <summary>
    /// Identifies component schemas that exist only to carry the discriminator of a
    /// <c>oneOf</c> polymorphic union. Each variant pulls such a base in via
    /// <c>allOf</c>, but the generator folds those fields into the variant and makes
    /// it inherit the abstract union parent (with the discriminator handled by
    /// <c>[JsonPolymorphic]</c>). Emitting the base as a standalone type therefore
    /// produces an unused, confusing public class (e.g. <c>BaseWaitStateDetails</c>).
    /// A base is reported only when it is referenced exclusively as the <c>allOf</c>
    /// base of union variants and nowhere else, so genuinely-shared bases are kept.
    /// </summary>
    private static HashSet<string> ComputeOrphanUnionBases(
        OpenApiDocument doc,
        Dictionary<string, List<string>> oneOfParents,
        Dictionary<string, string> variantToParent,
        Dictionary<string, (string PropertyName, Dictionary<string, string> ValueToVariant)> discriminators,
        HashSet<string> requestSchemaNames)
    {
        var orphans = new HashSet<string>(StringComparer.Ordinal);
        if (doc.Components?.Schemas == null)
            return orphans;

        // Candidate bases: schemas pulled in via a union variant's top-level allOf that
        // are *discriminator-only* — i.e. their sole property is the union's
        // discriminator. A composed mixin that contributes real fields is NOT a
        // candidate (its fields matter), so it is never suppressed here.
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, schema) in doc.Components.Schemas)
        {
            if (!variantToParent.TryGetValue(SanitizeTypeName(name), out var parent))
                continue;
            if (!discriminators.TryGetValue(parent, out var disc))
                continue;   // no discriminator → cannot identify a discriminator-only base
            foreach (var allOf in schema.AllOf ?? [])
            {
                var refId = GetRefId(allOf);
                if (refId == null)
                    continue;
                if (doc.Components.Schemas.TryGetValue(refId, out var baseSchema)
                    && IsDiscriminatorOnlyBase(baseSchema, disc.PropertyName))
                {
                    candidates.Add(SanitizeTypeName(refId));
                }
            }
        }
        if (candidates.Count == 0)
            return orphans;

        // Collect every schema reference EXCEPT a variant's allOf ref to one of the
        // discriminator-only bases above; any other reference (including a variant's
        // allOf ref to a real mixin) is a genuine use that disqualifies suppression.
        var referencedElsewhere = new HashSet<string>(StringComparer.Ordinal);
        void Collect(IOpenApiSchema? s)
        {
            if (s == null)
                return;
            // A $ref node is a proxy that forwards member access to its target. Record
            // the reference and stop — the target component is walked on its own in the
            // outer loop, where the discriminator-base exclusion is applied. Recursing
            // here would traverse into the target and defeat that exclusion.
            var rid = GetRefId(s);
            if (rid != null)
            {
                referencedElsewhere.Add(SanitizeTypeName(rid));
                return;
            }
            if (s.Properties != null)
                foreach (var p in s.Properties.Values)
                    Collect(p);
            Collect(s.Items);
            foreach (var v in s.OneOf ?? [])
                Collect(v);
            foreach (var v in s.AnyOf ?? [])
                Collect(v);
            foreach (var a in s.AllOf ?? [])
                Collect(a);
        }

        foreach (var (name, schema) in doc.Components.Schemas)
        {
            var isVariant = variantToParent.ContainsKey(SanitizeTypeName(name));
            if (schema.Properties != null)
                foreach (var p in schema.Properties.Values)
                    Collect(p);
            Collect(schema.Items);
            foreach (var v in schema.OneOf ?? [])
                Collect(v);
            foreach (var v in schema.AnyOf ?? [])
                Collect(v);
            foreach (var a in schema.AllOf ?? [])
            {
                // Only a variant's allOf ref to a discriminator-only base is suppressible;
                // skip exactly those and count everything else (e.g. composed mixins).
                if (isVariant && GetRefId(a) is { } rid && candidates.Contains(SanitizeTypeName(rid)))
                    continue;
                Collect(a);
            }
        }

        // A base used directly as an operation parameter, request body, or response
        // schema is a genuine use too — walk the paths so it is not suppressed.
        if (doc.Paths != null)
        {
            foreach (var (_, pathItem) in doc.Paths)
            {
                if (pathItem.Operations is not { } pathOps)
                    continue;
                foreach (var (_, op) in pathOps)
                {
                    foreach (var p in op.Parameters ?? (IList<IOpenApiParameter>)Array.Empty<IOpenApiParameter>())
                        Collect(p.Schema);
                    if (op.RequestBody?.Content != null)
                        foreach (var (_, mt) in op.RequestBody.Content)
                            Collect(mt.Schema);
                    if (op.Responses != null)
                        foreach (var (_, resp) in op.Responses)
                            if (resp.Content != null)
                                foreach (var (_, mt) in resp.Content)
                                    Collect(mt.Schema);
                }
            }
        }

        foreach (var c in candidates)
        {
            if (referencedElsewhere.Contains(c))
                continue;                       // used as a real type somewhere → keep
            if (requestSchemaNames.Contains(c))
                continue;                       // used directly as a request body → keep
            if (oneOfParents.ContainsKey(c))
                continue;                       // it is itself a union parent → keep
            if (variantToParent.ContainsKey(c))
                continue;                       // it is itself a union variant → keep
            orphans.Add(c);
        }
        return orphans;
    }

    /// <summary>
    /// True when <paramref name="schema"/> is a plain object whose only property is the
    /// union discriminator <paramref name="discriminatorProperty"/> and which composes
    /// nothing else — i.e. it exists purely to carry the discriminator.
    /// </summary>
    private static bool IsDiscriminatorOnlyBase(IOpenApiSchema schema, string discriminatorProperty)
        => (schema.AllOf is null || schema.AllOf.Count == 0)
            && (schema.OneOf is null || schema.OneOf.Count == 0)
            && (schema.AnyOf is null || schema.AnyOf.Count == 0)
            && schema.Properties is { Count: 1 }
            && schema.Properties.ContainsKey(discriminatorProperty);

    /// <summary>
    /// For an inline oneOf body schema, find a matching component oneOf schema
    /// by comparing the required fields of inline variants to component variants.
    /// </summary>
    private static string? FindMatchingOneOfComponent(
        OpenApiDocument doc,
        IOpenApiSchema inlineSchema,
        Dictionary<string, List<string>> oneOfParents)
    {
        if (inlineSchema.OneOf is not { Count: > 0 })
            return null;
        if (doc.Components?.Schemas == null)
            return null;

        // Collect required field sets from inline variants
        var inlineRequiredSets = inlineSchema.OneOf
            .Select(v => new HashSet<string>(v.Required ?? (ISet<string>)new HashSet<string>()))
            .Where(s => s.Count > 0)
            .ToList();

        if (inlineRequiredSets.Count != inlineSchema.OneOf.Count || inlineRequiredSets.Count == 0)
            return null;

        // Search component oneOf schemas for matching required fields
        foreach (var (parentName, variantNames) in oneOfParents)
        {
            if (variantNames.Count != inlineRequiredSets.Count)
                continue;

            // Get the required fields from each component variant
            var componentRequiredSets = new List<HashSet<string>>();
            bool allResolved = true;
            foreach (var variantName in variantNames)
            {
                // Find the original schema name
                var entry = doc.Components.Schemas.FirstOrDefault(kv => SanitizeTypeName(kv.Key) == variantName);
                if (entry.Value == null)
                { allResolved = false; break; }
                componentRequiredSets.Add(new HashSet<string>(entry.Value.Required ?? (ISet<string>)new HashSet<string>()));
            }
            if (!allResolved)
                continue;

            // Check if the required field sets match (in any order)
            var matched = new bool[inlineRequiredSets.Count];
            bool allMatched = true;
            foreach (var componentSet in componentRequiredSets)
            {
                bool found = false;
                for (int i = 0; i < inlineRequiredSets.Count; i++)
                {
                    if (!matched[i] && componentSet.SetEquals(inlineRequiredSets[i]))
                    {
                        matched[i] = true;
                        found = true;
                        break;
                    }
                }
                if (!found)
                { allMatched = false; break; }
            }

            if (allMatched)
                return parentName;
        }

        return null;
    }

    /// <summary>
    /// For a oneOf schema with mixed primitive/class variants (FilterProperty pattern),
    /// finds and returns the resolved schema of the non-primitive variant.
    /// Returns null if the pattern doesn't match (e.g. all variants are primitive).
    /// </summary>
    private static IOpenApiSchema? FindNonPrimitiveOneOfVariant(IOpenApiSchema schema, OpenApiDocument doc)
    {
        if (schema.OneOf is not { Count: 2 })
            return null;

        foreach (var variant in schema.OneOf)
        {
            // Resolve $ref if present
            var resolved = GetRefId(variant) != null && doc.Components?.Schemas != null
                && doc.Components.Schemas.TryGetValue(GetRefId(variant)!, out var refSchema)
                ? refSchema : variant;

            // Skip primitive variants (inline primitives or allOf-wrapped primitives/enums)
            if (IsPrimitiveSchemaResolved(resolved, doc))
                continue;

            // This is the non-primitive (class) variant
            return resolved;
        }

        return null;
    }

    /// <summary>
    /// The primitive (exact-match) variant of a 2-way <c>oneOf</c>, returned as the
    /// original variant (a <c>$ref</c> or an inline primitive schema) so it maps to its
    /// declared/underlying type. Used as a fallback for the exact-match value type when
    /// the advanced variant has no <c>$eq</c> operator to borrow the type from.
    /// </summary>
    private static IOpenApiSchema? FindPrimitiveOneOfVariantRef(IOpenApiSchema schema, OpenApiDocument doc)
    {
        if (schema.OneOf is not { Count: 2 })
            return null;

        foreach (var variant in schema.OneOf)
        {
            var resolved = GetRefId(variant) != null && doc.Components?.Schemas != null
                && doc.Components.Schemas.TryGetValue(GetRefId(variant)!, out var refSchema)
                ? refSchema : variant;

            if (IsPrimitiveSchemaResolved(resolved, doc))
                return variant;
        }

        return null;
    }

    /// <summary>
    /// Build a set of schema type names that are used as request bodies.
    /// Includes oneOf variant names when a parent is used as a body type.
    /// </summary>
    private static HashSet<string> BuildRequestSchemaNames(
        OpenApiDocument doc, List<OperationMeta> operations)
    {
        var (oneOfParents, _, _) = BuildOneOfMaps(doc);
        var names = new HashSet<string>();

        foreach (var op in operations)
        {
            if (op.BodyTypeName == null)
                continue;
            names.Add(op.BodyTypeName);

            // If the body type is a oneOf parent, include all its variants
            if (oneOfParents.TryGetValue(op.BodyTypeName, out var variants))
            {
                foreach (var v in variants)
                    names.Add(v);
            }
        }

        return names;
    }

    private static string GenerateModels(OpenApiDocument doc, SpecMetadata metadata, Dictionary<string, IOpenApiSchema> inlineSchemas, HashSet<string> requestSchemaNames, EnumValueLedger enumLedger)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("// Generated from OpenAPI spec. DO NOT EDIT.");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System.Text.Json.Serialization;");
        sb.AppendLine();
        sb.AppendLine("namespace Camunda.Orchestration.Sdk;");
        sb.AppendLine();

        if (doc.Components?.Schemas == null)
            return sb.ToString();

        var (oneOfParents, variantToParent, discriminators) = BuildOneOfMaps(doc);
        var orphanUnionBases = ComputeOrphanUnionBases(doc, oneOfParents, variantToParent, discriminators, requestSchemaNames);

        // Collect inline string enum properties across all schemas so we can
        // emit them as typed enums and reference them in property declarations.
        var inlineEnums = CollectInlineEnums(doc, inlineSchemas);
        var inlineEnumTypeNames = new HashSet<string>(
            inlineEnums.Values.Select(e => e.EnumTypeName), StringComparer.Ordinal);

        var extraValueSubclasses = ComputeExtraValueSubclasses(
            doc, discriminators, inlineEnumTypeNames.Concat(inlineSchemas.Keys));
        var unsealedVariants = extraValueSubclasses.Values
            .SelectMany(list => list.Select(e => e.Variant))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var entry in inlineEnums.Values.OrderBy(e => e.EnumTypeName))
        {
            EmitInlineEnum(sb, entry.EnumTypeName, entry.PropSchema, enumLedger);
        }

        foreach (var (name, schema) in doc.Components.Schemas.OrderBy(kv => kv.Key))
        {
            var typeName = SanitizeTypeName(name);

            // Skip array-type component schemas — they are resolved inline in MapType
            if (SchemaTypeName(schema) == "array")
                continue;

            // Skip discriminator-only bases of a oneOf union: their fields are folded
            // into each variant, so emitting them yields an unused public type.
            if (orphanUnionBases.Contains(typeName))
                continue;

            // x-clearable date-times (ClearableDateTime) are not a type of their own: the
            // properties that use them stay DateTimeOffset? and gain a clear (see
            // CSharpClientGenerator.ClearableDateTime.cs). Emitting them would yield a
            // string-valued key struct.
            if (TryMapClearableDateTime(schema, doc))
                continue;

            // Union of semantic keys — generate with implicit conversion operators and cross-type equality
            if (metadata.IsSemanticKeyUnion(name))
            {
                var branches = metadata.GetSemanticKeyUnionBranches(name)!
                    .Select(SanitizeTypeName).ToList();
                GenerateSemanticKeyUnionStruct(sb, typeName, schema, doc, branches);
                continue;
            }

            // Skip schemas that are semantic keys or primitive scalars — generate as domain structs
            if (metadata.IsSemanticKey(name) || IsPrimitiveSchemaResolved(schema, doc))
            {
                GenerateDomainStruct(sb, typeName, schema, doc);
                continue;
            }

            if (schema.Enum?.Count > 0 && SchemaTypeName(schema) == "string")
            {
                // Generate enum
                sb.AppendLine($"/// <summary>");
                AppendXmlDocLines(sb, schema.Description ?? name, "");
                sb.AppendLine($"/// </summary>");
                sb.AppendLine($"[JsonConverter(typeof(JsonStringEnumConverter))]");
                sb.AppendLine($"public enum {typeName}");
                sb.AppendLine("{");
                EmitEnumMembers(sb, typeName, schema, enumLedger, e => metadata.GetDeprecatedEnumMemberVersion(name, e));
                sb.AppendLine("}");
                sb.AppendLine();
                continue;
            }

            // oneOf parent schemas → abstract class with [JsonDerivedType] attributes
            if (oneOfParents.TryGetValue(typeName, out var variants))
            {
                sb.AppendLine($"/// <summary>");
                AppendXmlDocLines(sb, schema.Description ?? name, "");
                sb.AppendLine($"/// </summary>");
                sb.AppendLine($"/// <remarks>");
                sb.AppendLine($"/// Use one of the following concrete types:");
                sb.AppendLine($"/// <list type=\"bullet\">");
                foreach (var variant in variants)
                    sb.AppendLine($"/// <item><description><see cref=\"{variant}\"/></description></item>");
                sb.AppendLine($"/// </list>");
                sb.AppendLine($"/// </remarks>");
                foreach (var variant in variants)
                    sb.AppendLine($"/// <seealso cref=\"{variant}\"/>");
                if (discriminators.TryGetValue(typeName, out var disc))
                    sb.AppendLine($"[JsonPolymorphic(TypeDiscriminatorPropertyName = \"{SafeEmit.SafeCSharpStringLiteral(disc.PropertyName)}\")]");
                foreach (var variant in variants)
                {
                    if (disc.ValueToVariant != null)
                    {
                        var matchingEntry = disc.ValueToVariant.FirstOrDefault(kv => kv.Value == variant);
                        if (matchingEntry.Key != null)
                        {
                            sb.AppendLine($"[JsonDerivedType(typeof({variant}), \"{SafeEmit.SafeCSharpStringLiteral(matchingEntry.Key)}\")]");
                            continue;
                        }
                    }
                    sb.AppendLine($"[JsonDerivedType(typeof({variant}))]");
                }
                var extras = extraValueSubclasses.GetValueOrDefault(typeName) ?? [];
                foreach (var extra in extras)
                    sb.AppendLine($"[JsonDerivedType(typeof({extra.ClassName}), \"{SafeEmit.SafeCSharpStringLiteral(extra.Value)}\")]");
                sb.AppendLine($"public abstract class {typeName} {{ }}");
                sb.AppendLine();
                foreach (var extra in extras)
                {
                    sb.AppendLine("/// <summary>");
                    sb.AppendLine($"/// A <see cref=\"{extra.Variant}\"/> whose <c>{SafeEmit.SafeXmlDocText(disc.PropertyName)}</c> is <c>{SafeEmit.SafeXmlDocText(extra.Value)}</c>.");
                    sb.AppendLine("/// </summary>");
                    sb.AppendLine($"public sealed class {extra.ClassName} : {extra.Variant} {{ }}");
                    sb.AppendLine();
                }
                continue;
            }

            // oneOf with mixed primitive/class variants (the advanced-filter pattern):
            //   XFilterProperty = oneOf[ XExactMatch (a bare scalar), AdvancedXFilter ({ $eq, … }) ]
            // The wire accepts EITHER form, so emit a class carrying the advanced operators
            // AND an ExactMatch member for the scalar branch, plus an implicit conversion
            // from the value type and a converter that serialises the bare value when only
            // the exact match is set. Dropping the scalar branch (the old behaviour) made the
            // bare form unreachable and broke newer-SDK ↔ older-server calls for these
            // fields (see #267).
            if (schema.OneOf is { Count: > 0 } && !oneOfParents.ContainsKey(typeName))
            {
                var classVariantSchema = FindNonPrimitiveOneOfVariant(schema, doc);
                if (classVariantSchema != null)
                {
                    var filterRequired = new HashSet<string>(
                        classVariantSchema.Required ?? new HashSet<string>());
                    var filterProperties = new Dictionary<string, IOpenApiSchema>();

                    // Collect properties from the variant, including allOf composition
                    // (transitively — see FlattenAllOf).
                    if (classVariantSchema.Properties != null)
                    {
                        foreach (var (propName, propSchema) in classVariantSchema.Properties)
                            filterProperties.TryAdd(propName, propSchema);
                    }
                    FlattenAllOf(classVariantSchema, doc, filterProperties, filterRequired);

                    // Value type of the exact-match branch: prefer the equality operator's
                    // type so ExactMatch and $eq agree; else the primitive variant's type.
                    string? exactType = null;
                    if (filterProperties.TryGetValue("$eq", out var eqSchema))
                        exactType = ResolvePropertyType(eqSchema, doc, inlineEnums, typeName, "$eq");
                    if (string.IsNullOrEmpty(exactType))
                    {
                        var primVariant = FindPrimitiveOneOfVariantRef(schema, doc);
                        if (primVariant != null)
                            exactType = ResolvePropertyType(primVariant, doc, inlineEnums, typeName, "exactMatch");
                    }
                    exactType = string.IsNullOrEmpty(exactType) ? null : exactType.TrimEnd('?');

                    sb.AppendLine($"/// <summary>");
                    AppendXmlDocLines(sb, schema.Description ?? name, "");
                    sb.AppendLine($"/// </summary>");
                    if (exactType != null)
                        sb.AppendLine($"[JsonConverter(typeof({typeName}JsonConverter))]");
                    sb.AppendLine($"public sealed class {typeName}");
                    sb.AppendLine("{");

                    if (exactType != null)
                    {
                        sb.AppendLine($"    /// <summary>");
                        sb.AppendLine($"    /// Matches the value exactly. Serialized as the bare value — the form");
                        sb.AppendLine($"    /// servers that predate advanced filtering on this field accept.");
                        sb.AppendLine($"    /// </summary>");
                        sb.AppendLine($"    public {exactType}? ExactMatch {{ get; set; }}");
                        sb.AppendLine();
                    }

                    var advancedOps = new List<(string Json, string Name, string Type)>();
                    foreach (var (propName, propSchema) in filterProperties)
                    {
                        var csharpType = ResolvePropertyType(propSchema, doc, inlineEnums, typeName, propName);
                        var csharpPropName = ToPascalCase(propName);
                        var isRequired = filterRequired.Contains(propName);
                        var isNullable = IsNullable(propSchema);

                        if ((!isRequired || isNullable) && !csharpType.EndsWith('?'))
                            csharpType += "?";

                        advancedOps.Add((propName, csharpPropName, csharpType));

                        if (!string.IsNullOrEmpty(propSchema.Description))
                        {
                            sb.AppendLine($"    /// <summary>");
                            AppendXmlDocLines(sb, propSchema.Description);
                            sb.AppendLine($"    /// </summary>");
                        }

                        sb.AppendLine($"    [JsonPropertyName(\"{SafeEmit.SafeCSharpStringLiteral(propName)}\")]");
                        var initializer = IsReferenceType(csharpType, doc, inlineEnumTypeNames) ? " = null!;" : "";
                        sb.AppendLine($"    public {csharpType} {csharpPropName} {{ get; set; }}{initializer}");
                        sb.AppendLine();
                    }

                    if (exactType != null)
                    {
                        sb.AppendLine($"    /// <summary>Wraps a bare value as an exact-match filter.</summary>");
                        sb.AppendLine($"    public static implicit operator {typeName}({exactType} value) => new() {{ ExactMatch = value }};");
                        sb.AppendLine();
                    }

                    sb.AppendLine("}");
                    sb.AppendLine();

                    if (exactType != null)
                        EmitFilterPropertyConverter(sb, typeName, exactType, advancedOps);

                    continue;
                }
            }

            // Determine if this class is a variant of a oneOf parent
            var baseClass = variantToParent.TryGetValue(typeName, out var parent) ? $" : {parent}" : "";

            // Check if this class has an optional tenantId property AND is used as a request body
            var tenantIdInfo = requestSchemaNames.Contains(typeName) ? GetOptionalTenantIdInfo(schema, doc) : null;
            // The ITenantIdsSettable interface's SetDefaultTenantIds method assigns the
            // class's own TenantIds property, so it may only be emitted on a class that
            // actually declares one. GetOptionalTenantIdsInfo descends into oneOf/anyOf
            // variants, which would qualify a union *base* whose variants agree on
            // tenantIds — but that base has no own TenantIds property, and the emitted
            // method would reference a non-existent member (a compile error). Gate on
            // the own-property shape so only a concrete body class qualifies (the
            // variant-descending agreement check still applies to the item type).
            var tenantIdsInfo = requestSchemaNames.Contains(typeName) && HasOptionalTenantIdsArrayDirect(schema, doc)
                ? GetOptionalTenantIdsInfo(schema, doc)
                : null;
            var tenantFilterGuard = tenantIdsInfo != null ? GetTenantFilterGuardInfo(schema, doc) : null;
            var ifaceList = new List<string>();
            if (tenantIdInfo != null)
                ifaceList.Add("global::Camunda.Orchestration.Sdk.ITenantIdSettable");
            if (tenantIdsInfo != null)
                ifaceList.Add("global::Camunda.Orchestration.Sdk.ITenantIdsSettable");
            var interfaces = ifaceList.Count == 0
                ? ""
                : (baseClass != "" ? ", " + string.Join(", ", ifaceList) : " : " + string.Join(", ", ifaceList));

            // Generate class
            sb.AppendLine($"/// <summary>");
            AppendXmlDocLines(sb, schema.Description ?? name, "");
            sb.AppendLine($"/// </summary>");
            var sealedModifier = unsealedVariants.Contains(typeName) ? "" : "sealed ";
            sb.AppendLine($"public {sealedModifier}class {typeName}{baseClass}{interfaces}");
            sb.AppendLine("{");

            var required = new HashSet<string>(schema.Required ?? new HashSet<string>());
            var properties = new Dictionary<string, IOpenApiSchema>(
                schema.Properties ?? new Dictionary<string, IOpenApiSchema>());

            // Handle allOf composition (transitively — see FlattenAllOf).
            FlattenAllOf(schema, doc, properties, required);

            // If this type is a variant of a polymorphic parent, skip the discriminator
            // property — it is managed by [JsonPolymorphic] on the base class and
            // re-declaring it on the derived type causes a conflict on .NET 10+.
            string? discriminatorPropToSkip = null;
            if (parent != null && discriminators.TryGetValue(parent, out var parentDisc))
                discriminatorPropToSkip = parentDisc.PropertyName;

            foreach (var (propName, propSchema) in properties)
            {
                if (propName == discriminatorPropToSkip)
                    continue;

                if (IsClearableDateTimeProperty(propSchema, doc, schema.Description, propName, typeName))
                {
                    EmitClearableDateTimeProperty(sb, typeName, propName, ToPascalCase(propName), propSchema.Description);
                    continue;
                }

                var csharpType = ResolvePropertyType(propSchema, doc, inlineEnums, typeName, propName);
                var csharpPropName = ToPascalCase(propName);
                // An older server may omit a property added after the schema first shipped
                // (x-properties-added-in-version): nullable, so absence is not a default value.
                var isRequired = required.Contains(propName) && !IsVersionOptional(name, propName);
                var isNullable = IsNullable(propSchema);

                if ((!isRequired || isNullable) && !csharpType.EndsWith('?'))
                    csharpType += "?";

                if (!string.IsNullOrEmpty(propSchema.Description))
                {
                    sb.AppendLine($"    /// <summary>");
                    AppendXmlDocLines(sb, propSchema.Description);
                    sb.AppendLine($"    /// </summary>");
                }

                sb.AppendLine($"    [JsonPropertyName(\"{SafeEmit.SafeCSharpStringLiteral(propName)}\")]");
                var initializer = IsReferenceType(csharpType, doc, inlineEnumTypeNames) ? " = null!;" : "";
                sb.AppendLine($"    public {csharpType} {csharpPropName} {{ get; set; }}{initializer}");
                sb.AppendLine();
            }

            if (tenantIdInfo != null)
                EmitSetDefaultTenantIdMethod(sb, tenantIdInfo.Value);
            if (tenantIdsInfo != null)
                EmitSetDefaultTenantIdsMethod(sb, tenantIdsInfo.Value, tenantFilterGuard);

            sb.AppendLine("}");
            sb.AppendLine();
        }

        // Generate classes for inline schemas (request/response bodies without $ref)
        foreach (var (typeName, schema) in inlineSchemas.OrderBy(kv => kv.Key))
        {
            GenerateClass(sb, typeName, schema, doc, inlineEnums, inlineEnumTypeNames, requestSchemaNames.Contains(typeName));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Emits a <see cref="System.Text.Json.Serialization.JsonConverter{T}"/> for an
    /// advanced-filter property so it round-trips its <c>oneOf</c> faithfully: a bare
    /// scalar when only <c>ExactMatch</c> is set, otherwise the <c>{ $eq, … }</c> object.
    /// Fully-qualified names keep this self-contained (no extra <c>using</c>).
    /// </summary>
    private static void EmitFilterPropertyConverter(
        StringBuilder sb, string typeName, string exactType, List<(string Json, string Name, string Type)> ops)
    {
        var hasAdvanced = ops.Count == 0
            ? "false"
            : string.Join(" || ", ops.Select(o => $"value.{o.Name} is not null"));

        sb.AppendLine($"/// <summary>Serializes <see cref=\"{typeName}\"/> as a bare exact-match value or an advanced filter object.</summary>");
        sb.AppendLine($"internal sealed class {typeName}JsonConverter : global::System.Text.Json.Serialization.JsonConverter<{typeName}>");
        sb.AppendLine("{");
        sb.AppendLine($"    public override {typeName}? Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (reader.TokenType == global::System.Text.Json.JsonTokenType.Null) return null;");
        sb.AppendLine("        if (reader.TokenType != global::System.Text.Json.JsonTokenType.StartObject)");
        sb.AppendLine($"            return new {typeName} {{ ExactMatch = global::System.Text.Json.JsonSerializer.Deserialize<{exactType}?>(ref reader, options) }};");
        sb.AppendLine($"        var result = new {typeName}();");
        sb.AppendLine("        while (reader.Read())");
        sb.AppendLine("        {");
        sb.AppendLine("            if (reader.TokenType == global::System.Text.Json.JsonTokenType.EndObject) break;");
        sb.AppendLine("            var prop = reader.GetString();");
        sb.AppendLine("            reader.Read();");
        sb.AppendLine("            switch (prop)");
        sb.AppendLine("            {");
        foreach (var o in ops)
            sb.AppendLine($"                case \"{SafeEmit.SafeCSharpStringLiteral(o.Json)}\": result.{o.Name} = global::System.Text.Json.JsonSerializer.Deserialize<{o.Type}>(ref reader, options); break;");
        sb.AppendLine("                default: reader.Skip(); break;");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("        return result;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    public override void Write(global::System.Text.Json.Utf8JsonWriter writer, {typeName} value, global::System.Text.Json.JsonSerializerOptions options)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var hasAdvanced = {hasAdvanced};");
        sb.AppendLine("        if (value.ExactMatch is not null && hasAdvanced)");
        sb.AppendLine($"            throw new global::System.Text.Json.JsonException(\"{typeName}: set either ExactMatch (a bare value) or advanced operators, not both.\");");
        sb.AppendLine("        if (value.ExactMatch is not null)");
        sb.AppendLine("        {");
        sb.AppendLine("            global::System.Text.Json.JsonSerializer.Serialize(writer, value.ExactMatch, options);");
        sb.AppendLine("            return;");
        sb.AppendLine("        }");
        sb.AppendLine("        writer.WriteStartObject();");
        foreach (var o in ops)
        {
            sb.AppendLine($"        if (value.{o.Name} is not null)");
            sb.AppendLine("        {");
            sb.AppendLine($"            writer.WritePropertyName(\"{SafeEmit.SafeCSharpStringLiteral(o.Json)}\");");
            sb.AppendLine($"            global::System.Text.Json.JsonSerializer.Serialize(writer, value.{o.Name}, options);");
            sb.AppendLine("        }");
        }
        sb.AppendLine("        writer.WriteEndObject();");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void GenerateClass(StringBuilder sb, string typeName, IOpenApiSchema schema, OpenApiDocument? doc = null, Dictionary<string, InlineEnumEntry>? inlineEnums = null, HashSet<string>? inlineEnumTypeNames = null, bool isRequestSchema = false)
    {
        var tenantIdInfo = isRequestSchema ? GetOptionalTenantIdInfo(schema, doc) : null;
        // See the component-class path: SetDefaultTenantIds assigns the class's own
        // TenantIds property, so only emit ITenantIdsSettable when the class declares
        // one (a union base whose variants merely agree on tenantIds has no such
        // property, and the emitted method would not compile).
        var tenantIdsInfo = isRequestSchema && HasOptionalTenantIdsArrayDirect(schema, doc)
            ? GetOptionalTenantIdsInfo(schema, doc)
            : null;
        var tenantFilterGuard = tenantIdsInfo != null ? GetTenantFilterGuardInfo(schema, doc) : null;
        var ifaceList = new List<string>();
        if (tenantIdInfo != null)
            ifaceList.Add("global::Camunda.Orchestration.Sdk.ITenantIdSettable");
        if (tenantIdsInfo != null)
            ifaceList.Add("global::Camunda.Orchestration.Sdk.ITenantIdsSettable");
        var interfaces = ifaceList.Count == 0 ? "" : " : " + string.Join(", ", ifaceList);

        sb.AppendLine($"/// <summary>");
        AppendXmlDocLines(sb, schema.Description ?? typeName, "");
        sb.AppendLine($"/// </summary>");
        sb.AppendLine($"public sealed class {typeName}{interfaces}");
        sb.AppendLine("{");

        var required = new HashSet<string>(schema.Required ?? new HashSet<string>());
        var properties = new Dictionary<string, IOpenApiSchema>(
            schema.Properties ?? new Dictionary<string, IOpenApiSchema>());

        // Handle allOf composition (transitively — see FlattenAllOf).
        FlattenAllOf(schema, doc, properties, required);

        foreach (var (propName, propSchema) in properties)
        {
            if (IsClearableDateTimeProperty(propSchema, doc, schema.Description, propName, typeName))
            {
                EmitClearableDateTimeProperty(sb, typeName, propName, ToPascalCase(propName), propSchema.Description);
                continue;
            }

            var csharpType = ResolvePropertyType(propSchema, doc, inlineEnums, typeName, propName);
            var csharpPropName = ToPascalCase(propName);
            var isRequired = required.Contains(propName);
            var isNullable = IsNullable(propSchema);

            if ((!isRequired || isNullable) && !csharpType.EndsWith('?'))
                csharpType += "?";

            if (!string.IsNullOrEmpty(propSchema.Description))
            {
                sb.AppendLine($"    /// <summary>");
                AppendXmlDocLines(sb, propSchema.Description);
                sb.AppendLine($"    /// </summary>");
            }

            sb.AppendLine($"    [JsonPropertyName(\"{SafeEmit.SafeCSharpStringLiteral(propName)}\")]");
            var initializer = IsReferenceType(csharpType, doc, inlineEnumTypeNames) ? " = null!;" : "";
            sb.AppendLine($"    public {csharpType} {csharpPropName} {{ get; set; }}{initializer}");
            sb.AppendLine();
        }

        if (tenantIdInfo != null)
            EmitSetDefaultTenantIdMethod(sb, tenantIdInfo.Value);
        if (tenantIdsInfo != null)
            EmitSetDefaultTenantIdsMethod(sb, tenantIdsInfo.Value, tenantFilterGuard);

        sb.AppendLine("}");
        sb.AppendLine();
    }

    /// <summary>
    /// Generates a strongly-typed readonly record struct for a primitive schema
    /// (nominal/branded type pattern — C# equivalent of TypeScript's branded types).
    /// </summary>
    private static void GenerateDomainStruct(StringBuilder sb, string typeName, IOpenApiSchema schema, OpenApiDocument doc)
    {
        var underlyingType = GetUnderlyingPrimitiveType(schema, doc);
        var isString = underlyingType == "string";
        var interfaceName = isString ? "global::Camunda.Orchestration.Sdk.ICamundaKey" : "global::Camunda.Orchestration.Sdk.ICamundaLongKey";
        // ICamundaLongKey mandates a `long` Value and a static AssumeExists(long) factory (the
        // CamundaLongKeyJsonConverter reflects AssumeExists(long)). Narrower integer primitives
        // (e.g. int32 IterationId) must be widened to long so the struct satisfies the interface.
        var valueType = isString ? underlyingType : "long";
        var (pattern, minLength, maxLength) = isString ? GetConstraints(schema, doc) : (null, null, null);

        sb.AppendLine($"/// <summary>");
        AppendXmlDocLines(sb, schema.Description ?? $"Strongly-typed wrapper for {typeName}.", "");
        sb.AppendLine($"/// </summary>");
        sb.AppendLine($"public readonly record struct {typeName} : {interfaceName}");
        sb.AppendLine("{");

        // Value property
        sb.AppendLine($"    /// <summary>The underlying {valueType} value.</summary>");
        sb.AppendLine($"    public {valueType} Value {{ get; }}");
        sb.AppendLine();

        // Private constructor
        sb.AppendLine($"    private {typeName}({valueType} value) => Value = value;");
        sb.AppendLine();

        // AssumeExists factory
        sb.AppendLine($"    /// <summary>");
        sb.AppendLine($"    /// Creates a <see cref=\"{typeName}\"/> from a raw {valueType} value.");
        sb.AppendLine($"    /// Use this when side-loading values not received from an API call.");
        sb.AppendLine($"    /// </summary>");
        sb.AppendLine($"    public static {typeName} AssumeExists({valueType} value)");
        sb.AppendLine("    {");

        if (isString)
        {
            // Build AssertConstraints call
            var constraintArgs = new List<string> { "value", $"\"{typeName}\"" };
            if (pattern != null)
                constraintArgs.Add($"pattern: \"{SafeEmit.SafeCSharpStringLiteral(pattern)}\"");
            if (minLength != null)
                constraintArgs.Add($"minLength: {minLength}");
            if (maxLength != null)
                constraintArgs.Add($"maxLength: {maxLength}");

            sb.AppendLine($"        global::Camunda.Orchestration.Sdk.CamundaKeyValidation.AssertConstraints({string.Join(", ", constraintArgs)});");
        }

        sb.AppendLine($"        return new {typeName}(value);");
        sb.AppendLine("    }");
        sb.AppendLine();

        // IsValid static method
        if (isString)
        {
            var checkArgs = new List<string> { "value" };
            if (pattern != null)
                checkArgs.Add($"pattern: \"{SafeEmit.SafeCSharpStringLiteral(pattern)}\"");
            if (minLength != null)
                checkArgs.Add($"minLength: {minLength}");
            if (maxLength != null)
                checkArgs.Add($"maxLength: {maxLength}");

            sb.AppendLine($"    /// <summary>Returns true if the value satisfies this type's constraints.</summary>");
            sb.AppendLine($"    public static bool IsValid(string value) =>");
            sb.AppendLine($"        global::Camunda.Orchestration.Sdk.CamundaKeyValidation.CheckConstraints({string.Join(", ", checkArgs)});");
            sb.AppendLine();
        }

        // ToString override
        sb.AppendLine($"    /// <inheritdoc />");
        sb.AppendLine($"    public override string ToString() => Value.ToString()!;");

        sb.AppendLine("}");
        sb.AppendLine();
    }

    /// <summary>
    /// Generates a strongly-typed readonly record struct for a schema that is a union of
    /// semantic key types (e.g. ScopeKey = ProcessInstanceKey | ElementInstanceKey).
    /// Emits implicit conversion operators from each branch type and cross-type == / != overloads
    /// so that branch values are directly assignable and comparable without casting.
    /// </summary>
    private static void GenerateSemanticKeyUnionStruct(StringBuilder sb, string typeName,
       IOpenApiSchema schema, OpenApiDocument doc, List<string> branchTypeNames)
    {
        var (pattern, minLength, maxLength) = GetConstraints(schema, doc);

        sb.AppendLine($"/// <summary>");
        AppendXmlDocLines(sb, schema.Description ?? $"Strongly-typed union wrapper for {typeName}.", "");
        sb.AppendLine($"/// </summary>");
        sb.AppendLine($"public readonly record struct {typeName} : global::Camunda.Orchestration.Sdk.ICamundaKey");
        sb.AppendLine("{");

        sb.AppendLine($"    /// <summary>The underlying string value.</summary>");
        sb.AppendLine($"    public string Value {{ get; }}");
        sb.AppendLine();

        sb.AppendLine($"    private {typeName}(string value) => Value = value;");
        sb.AppendLine();

        // AssumeExists factory
        sb.AppendLine($"    /// <summary>");
        sb.AppendLine($"    /// Creates a <see cref=\"{typeName}\"/> from a raw string value.");
        sb.AppendLine($"    /// Use this when side-loading values not received from an API call.");
        sb.AppendLine($"    /// </summary>");
        sb.AppendLine($"    public static {typeName} AssumeExists(string value)");
        sb.AppendLine("    {");
        var constraintArgs = new List<string> { "value", $"\"{typeName}\"" };
        if (pattern != null)
            constraintArgs.Add($"pattern: \"{SafeEmit.SafeCSharpStringLiteral(pattern)}\"");
        if (minLength != null)
            constraintArgs.Add($"minLength: {minLength}");
        if (maxLength != null)
            constraintArgs.Add($"maxLength: {maxLength}");
        sb.AppendLine($"        global::Camunda.Orchestration.Sdk.CamundaKeyValidation.AssertConstraints({string.Join(", ", constraintArgs)});");
        sb.AppendLine($"        return new {typeName}(value);");
        sb.AppendLine("    }");
        sb.AppendLine();

        // IsValid
        var checkArgs = new List<string> { "value" };
        if (pattern != null)
            checkArgs.Add($"pattern: \"{SafeEmit.SafeCSharpStringLiteral(pattern)}\"");
        if (minLength != null)
            checkArgs.Add($"minLength: {minLength}");
        if (maxLength != null)
            checkArgs.Add($"maxLength: {maxLength}");
        sb.AppendLine($"    /// <summary>Returns true if the value satisfies this type's constraints.</summary>");
        sb.AppendLine($"    public static bool IsValid(string value) =>");
        sb.AppendLine($"        global::Camunda.Orchestration.Sdk.CamundaKeyValidation.CheckConstraints({string.Join(", ", checkArgs)});");
        sb.AppendLine();

        // Implicit conversion operators from each branch type
        foreach (var branch in branchTypeNames)
        {
            sb.AppendLine($"    /// <summary>Implicitly converts a <see cref=\"{branch}\"/> to <see cref=\"{typeName}\"/>.</summary>");
            sb.AppendLine($"    public static implicit operator {typeName}({branch} key) => new {typeName}(key.Value);");
            sb.AppendLine();
        }

        // Cross-type == / != overloads for each branch type
        foreach (var branch in branchTypeNames)
        {
            sb.AppendLine($"    /// <summary>Compares a <see cref=\"{typeName}\"/> and a <see cref=\"{branch}\"/> by value.</summary>");
            sb.AppendLine($"    public static bool operator ==({typeName} left, {branch} right) => left.Value == right.Value;");
            sb.AppendLine($"    /// <summary>Compares a <see cref=\"{typeName}\"/> and a <see cref=\"{branch}\"/> by value.</summary>");
            sb.AppendLine($"    public static bool operator !=({typeName} left, {branch} right) => left.Value != right.Value;");
            sb.AppendLine();
        }

        // ToString override
        sb.AppendLine($"    /// <inheritdoc />");
        sb.AppendLine($"    public override string ToString() => Value.ToString()!;");

        sb.AppendLine("}");
        sb.AppendLine();
    }

    /// <summary>
    /// Resolves the underlying primitive C# type for a schema, traversing allOf composition.
    /// </summary>
    private static string GetUnderlyingPrimitiveType(IOpenApiSchema schema, OpenApiDocument doc)
    {
        var typed = ResolveTypedSchema(schema, doc, new HashSet<string>(StringComparer.Ordinal));
        return typed != null ? MapPrimitiveType(typed) : "string"; // fallback
    }

    /// <summary>
    /// Walks a schema's allOf composition (resolving <c>$ref</c>s and recursing
    /// into nested allOf) to find the first fragment that declares a concrete
    /// type. Returns null if none is found. A composing fragment may itself be an
    /// allOf wrapper (e.g. AuditLogKey → LongKey), so the search must be transitive.
    /// </summary>
    private static IOpenApiSchema? ResolveTypedSchema(IOpenApiSchema schema, OpenApiDocument doc, HashSet<string> visited)
    {
        if (SchemaTypeName(schema) != null)
            return schema;

        foreach (var allOf in schema.AllOf ?? [])
        {
            var refId = GetRefId(allOf);
            var resolved = allOf;
            if (refId != null)
            {
                if (!visited.Add(refId))
                    continue;
                if (doc.Components?.Schemas != null
                    && doc.Components.Schemas.TryGetValue(refId, out var refSchema))
                    resolved = refSchema;
            }
            var found = ResolveTypedSchema(resolved, doc, visited);
            if (found != null)
                return found;
        }

        return null;
    }

    /// <remarks>
    /// The caller must validate <paramref name="specHash"/> before invoking this method.
    /// </remarks>
    private static string GenerateSpecHash(string specHash)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("// Generated from OpenAPI spec. DO NOT EDIT.");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Camunda.Orchestration.Sdk;");
        sb.AppendLine();
        sb.AppendLine("public partial class CamundaClient");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// SHA-256 digest of the OpenAPI spec this SDK was generated from.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine($"    public const string SpecHash = \"{SafeEmit.SafeCSharpStringLiteral(specHash)}\";");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateClientMethods(List<OperationMeta> operations, Dictionary<string, List<string>> operationExamples)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("// Generated from OpenAPI spec. DO NOT EDIT.");
        sb.AppendLine();
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("namespace Camunda.Orchestration.Sdk;");
        sb.AppendLine();
        sb.AppendLine("public partial class CamundaClient");
        sb.AppendLine("{");

        foreach (var op in operations)
        {
            GenerateMethod(sb, op, operationExamples);
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void GenerateMethod(StringBuilder sb, OperationMeta op, Dictionary<string, List<string>> operationExamples)
    {
        // XML doc
        sb.AppendLine($"    /// <summary>");
        if (!string.IsNullOrEmpty(op.Summary))
            AppendXmlDocLines(sb, op.Summary);
        if (!string.IsNullOrEmpty(op.Description))
            AppendXmlDocLines(sb, op.Description);
        sb.AppendLine($"    /// </summary>");

        // Inject code examples into <remarks> (shown in IntelliSense) and <example> (for doc generators)
        if (operationExamples.TryGetValue(op.OriginalOperationId, out var examples))
        {
            sb.AppendLine($"    /// <remarks>");
            sb.AppendLine($"    /// Operation: {SafeEmit.SafeXmlDocText(op.OriginalOperationId)}");
            for (var i = 0; i < examples.Count; i++)
            {
                var exampleCode = examples[i];
                var exampleHeading = examples.Count == 1 ? "Example:" : $"Example {i + 1}:";
                sb.AppendLine($"    /// <para><b>{exampleHeading}</b></para>");
                sb.AppendLine($"    /// <code>");
                foreach (var line in exampleCode.Split('\n'))
                {
                    var trimmed = line.TrimEnd('\r');
                    sb.AppendLine($"    /// {SafeEmit.SafeXmlDocText(trimmed)}");
                }
                sb.AppendLine($"    /// </code>");
            }
            sb.AppendLine($"    /// </remarks>");

            for (var i = 0; i < examples.Count; i++)
            {
                var exampleCode = examples[i];
                var exampleHeading = examples.Count == 1 ? "Example:" : $"Example {i + 1}:";
                sb.AppendLine($"    /// <example>");
                sb.AppendLine($"    /// <para><b>{exampleHeading}</b></para>");
                sb.AppendLine($"    /// <code>");
                foreach (var line in exampleCode.Split('\n'))
                {
                    var trimmed = line.TrimEnd('\r');
                    sb.AppendLine($"    /// {SafeEmit.SafeXmlDocText(trimmed)}");
                }
                sb.AppendLine($"    /// </code>");
                sb.AppendLine($"    /// </example>");
            }
        }
        else
        {
            sb.AppendLine($"    /// <remarks>Operation: {SafeEmit.SafeXmlDocText(op.OriginalOperationId)}</remarks>");
        }

        // Build parameters
        var methodParams = new List<string>();
        foreach (var p in op.PathParams)
            methodParams.Add($"{p.Type} {ToCamelCase(p.Name)}");
        if (op.HasBody && !op.IsMultipart && op.BodyTypeName != null)
        {
            if (op.HasSchemalessBody)
            {
                // A schemaless (untyped) body is `object`. Emitting it as an
                // *optional* `object? body = null` positioned before `ct`
                // silently breaks existing positional-token callers: in
                // `Op(key, cancellationToken)` the token boxes into `object?
                // body` and `ct` falls back to its default, so cancellation is
                // serialized as the body instead of being propagated. Make the
                // body *required* here (a CancellationToken can no longer be a
                // better match for it than for `ct`) and emit a separate no-body
                // overload below that restores the original
                // `(..., CancellationToken ct = default)` signature. Issue #469.
                methodParams.Add("object body");
            }
            else
            {
                // Optional request bodies (requestBody.required: false) are
                // nullable and default to null so callers can omit them,
                // mirroring the JS SDK's `body?: T` (issue #469).
                methodParams.Add(op.IsBodyOptional
                    ? $"{op.BodyTypeName}? body = null"
                    : $"{op.BodyTypeName} body");
            }
        }
        if (op.IsMultipart)
            methodParams.Add("MultipartFormDataContent content");
        foreach (var q in op.QueryParams)
        {
            var type = q.Required ? q.Type : q.Type + "?";
            methodParams.Add($"{type} {ToCamelCase(q.Name)}{(q.Required ? "" : " = null")}");
        }
        if (op.IsEventuallyConsistent)
            methodParams.Add($"ConsistencyOptions<{(op.IsVoidResponse ? "object" : op.ResponseTypeName)}>? consistency = null");
        methodParams.Add("CancellationToken ct = default");

        var returnType = op.IsVoidResponse ? "Task" : $"Task<{op.ResponseTypeName}>";
        var paramsStr = string.Join(", ", methodParams);

        sb.AppendLine($"    public async {returnType} {op.OperationId}Async({paramsStr})");
        sb.AppendLine("    {");

        // Build path with parameter substitution
        var pathExpr = SafeEmit.SafeCSharpStringLiteral(op.Path);
        foreach (var p in op.PathParams)
        {
            pathExpr = pathExpr.Replace($"{{{p.Name}}}", $"{{Uri.EscapeDataString(FormatParam({ToCamelCase(p.Name)}))}}");
        }

        // Add query string
        if (op.QueryParams.Count > 0)
        {
            sb.AppendLine("        var queryParts = new List<string>();");
            foreach (var q in op.QueryParams)
            {
                var varName = ToCamelCase(q.Name);
                if (q.Required)
                    sb.AppendLine($"        queryParts.Add(\"{SafeEmit.SafeCSharpStringLiteral(q.Name)}=\" + Uri.EscapeDataString(FormatParam({varName})));");
                else
                    sb.AppendLine($"        if ({varName} != null) queryParts.Add(\"{SafeEmit.SafeCSharpStringLiteral(q.Name)}=\" + Uri.EscapeDataString(FormatParam({varName})));");
            }
            sb.AppendLine($"        var path = queryParts.Count > 0 ? $\"{pathExpr}?{{string.Join(\"&\", queryParts)}}\" : $\"{pathExpr}\";");
        }
        else
        {
            sb.AppendLine($"        var path = $\"{pathExpr}\";");
        }

        // Inject default tenant ID enrichment for operations with optional tenantId in body
        if (op.HasOptionalTenantIdInBody && op.HasBody && !op.IsMultipart)
        {
            sb.AppendLine($"        if (body is ITenantIdSettable __t) __t.SetDefaultTenantId(_config.DefaultTenantId);");
        }

        // Inject default tenant ID enrichment for operations with optional plural
        // `tenantIds` array in body (e.g. activateJobs). The singular DefaultTenantId
        // is wrapped into a single-element list when the caller omits TenantIds.
        // See issue #123 / orchestration-cluster-api-js#170.
        if (op.HasOptionalTenantIdsInBody && op.HasBody && !op.IsMultipart)
        {
            sb.AppendLine($"        if (body is ITenantIdsSettable __ts) __ts.SetDefaultTenantIds(_config.DefaultTenantId);");
        }

        // Inject default tenant ID into multipart content when applicable
        if (op.HasOptionalTenantIdInBody && op.IsMultipart)
        {
            sb.AppendLine($"        if (_config.DefaultTenantId != null)");
            sb.AppendLine($"        {{");
            sb.AppendLine($"            var hasTenant = content.Any(p => p.Headers.ContentDisposition?.Name?.Trim('\"') == \"tenantId\");");
            sb.AppendLine($"            if (!hasTenant)");
            sb.AppendLine($"                content.Add(new StringContent(_config.DefaultTenantId), \"tenantId\");");
            sb.AppendLine($"        }}");
        }

        // Normalize once: HttpMethod.Method is canonicalized to uppercase for the well-known
        // verbs by HttpClient, but defensively upper-case here in case the OpenAPI reader
        // surfaces a lowercase verb (e.g. via a custom HttpMethod ctor). Unknown verbs throw
        // rather than silently degrading to GET, which would mask spec bugs.
        var verbUpper = op.Verb.Method.ToUpperInvariant();
        var httpMethod = verbUpper switch
        {
            "GET" => "HttpMethod.Get",
            "POST" => "HttpMethod.Post",
            "PUT" => "HttpMethod.Put",
            "DELETE" => "HttpMethod.Delete",
            "PATCH" => "HttpMethod.Patch",
            _ => throw new InvalidOperationException(
                $"Unsupported HTTP verb '{op.Verb.Method}' on operation '{op.OriginalOperationId}'."),
        };
        var isGetLiteral = verbUpper == "GET" ? "true" : "false";
        var safeOpId = SafeEmit.SafeCSharpStringLiteral(op.OriginalOperationId);

        // Generate the call. For a schemaless body the no-body overload sends
        // an empty object (`{}`); the body overload here forwards the caller's
        // required `object body` directly. The JS SDK sends an empty JSON
        // object for these operations (e.g. cancelBatchOperation), and the
        // conformance suite asserts parity (issue #469).
        var bodyArg = op.IsMultipart ? "null" : (op.HasBody ? "body" : "null");
        var rootServerArg = op.UsesRootServer ? "useRootServer: true, " : "useRootServer: false, ";

        if (op.IsEventuallyConsistent)
        {
            sb.AppendLine("        if (consistency != null && consistency.WaitUpToMs > 0)");
            sb.AppendLine("        {");
            if (op.IsVoidResponse)
            {
                if (op.IsMultipart)
                {
                    sb.AppendLine($"            await EventualPoller.PollAsync(\"{safeOpId}\", {isGetLiteral},");
                    sb.AppendLine($"                async attemptCt => {{ await InvokeWithRetryAsync(() => SendMultipartAsync<object>(path, content, {rootServerArg}attemptCt), \"{safeOpId}\", {op.IsExemptFromBackpressure.ToString().ToLowerInvariant()}, attemptCt); return new object(); }},");
                    sb.AppendLine($"                consistency!, _logger, _timeProvider, ct);");
                }
                else
                {
                    sb.AppendLine($"            await EventualPoller.PollAsync(\"{safeOpId}\", {isGetLiteral},");
                    sb.AppendLine($"                async attemptCt => {{ await SendVoidAsync({httpMethod}, path, {bodyArg}, {rootServerArg}attemptCt); return new object(); }},");
                    sb.AppendLine($"                consistency!, _logger, _timeProvider, ct);");
                }
                sb.AppendLine("            return;");
            }
            else
            {
                if (op.IsMultipart)
                {
                    sb.AppendLine($"            return await EventualPoller.PollAsync(\"{safeOpId}\", {isGetLiteral},");
                    sb.AppendLine($"                attemptCt => InvokeWithRetryAsync(() => SendMultipartAsync<{op.ResponseTypeName}>(path, content, {rootServerArg}attemptCt), \"{safeOpId}\", {op.IsExemptFromBackpressure.ToString().ToLowerInvariant()}, attemptCt),");
                    sb.AppendLine($"                consistency!, _logger, _timeProvider, ct);");
                }
                else if (op.IsBinaryResponse)
                {
                    sb.AppendLine($"            return await EventualPoller.PollAsync(\"{safeOpId}\", {isGetLiteral},");
                    sb.AppendLine($"                attemptCt => InvokeWithRetryAsync(() => SendBinaryAsync({httpMethod}, path, {bodyArg}, {rootServerArg}attemptCt), \"{safeOpId}\", {op.IsExemptFromBackpressure.ToString().ToLowerInvariant()}, attemptCt),");
                    sb.AppendLine($"                consistency!, _logger, _timeProvider, ct);");
                }
                else
                {
                    sb.AppendLine($"            return await EventualPoller.PollAsync(\"{safeOpId}\", {isGetLiteral},");
                    sb.AppendLine($"                attemptCt => InvokeWithRetryAsync(() => SendAsync<{op.ResponseTypeName}>({httpMethod}, path, {bodyArg}, {rootServerArg}attemptCt), \"{safeOpId}\", {op.IsExemptFromBackpressure.ToString().ToLowerInvariant()}, attemptCt),");
                    sb.AppendLine($"                consistency!, _logger, _timeProvider, ct);");
                }
            }
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        if (op.IsMultipart)
        {
            var returnKw = op.IsVoidResponse ? "" : "return ";
            sb.AppendLine($"        {returnKw}await InvokeWithRetryAsync(() => SendMultipartAsync<{op.ResponseTypeName}>(path, content, {rootServerArg}ct), \"{safeOpId}\", {op.IsExemptFromBackpressure.ToString().ToLowerInvariant()}, ct);");
        }
        else if (op.IsVoidResponse)
        {
            sb.AppendLine($"        await InvokeWithRetryAsync(async () => {{ await SendVoidAsync({httpMethod}, path, {bodyArg}, {rootServerArg}ct); return 0; }}, \"{safeOpId}\", {op.IsExemptFromBackpressure.ToString().ToLowerInvariant()}, ct);");
        }
        else if (op.IsBinaryResponse)
        {
            sb.AppendLine($"        return await InvokeWithRetryAsync(() => SendBinaryAsync({httpMethod}, path, {bodyArg}, {rootServerArg}ct), \"{safeOpId}\", {op.IsExemptFromBackpressure.ToString().ToLowerInvariant()}, ct);");
        }
        else
        {
            var returnKw = op.IsEventuallyConsistent ? "return " : "return ";
            sb.AppendLine($"        {returnKw}await InvokeWithRetryAsync(() => SendAsync<{op.ResponseTypeName}>({httpMethod}, path, {bodyArg}, {rootServerArg}ct), \"{safeOpId}\", {op.IsExemptFromBackpressure.ToString().ToLowerInvariant()}, ct);");
        }

        sb.AppendLine("    }");
        sb.AppendLine();

        // For a schemaless (untyped) body the body parameter is required (see
        // above), so emit a no-body overload that preserves the original
        // `(pathParams..., CancellationToken ct = default)` signature and sends
        // no request body — matching the python, go, java, php, rust and d
        // SDKs for these operations (e.g. cancelBatchOperation; issue #643,
        // which replaced the earlier `{}` payload). This keeps existing
        // positional-token callers (`Op(key, ct)`) binding to `ct`, since the
        // no-body overload is an exact, better match than the body overload for
        // a trailing CancellationToken argument. Guarded by `!IsMultipart` to
        // mirror the body-parameter emission above (a multipart operation has a
        // `content` parameter, not an `object body`). Issue #469.
        if (op.HasSchemalessBody && !op.IsMultipart)
        {
            var fwdParams = new List<string>();
            var fwdArgs = new List<string>();
            foreach (var p in op.PathParams)
            {
                fwdParams.Add($"{p.Type} {ToCamelCase(p.Name)}");
                fwdArgs.Add(ToCamelCase(p.Name));
            }
            // Body position: forward null so no request body is sent (the
            // Send*Async helpers skip content for a null body). Issue #643.
            fwdArgs.Add("null!");
            foreach (var q in op.QueryParams)
            {
                var type = q.Required ? q.Type : q.Type + "?";
                fwdParams.Add($"{type} {ToCamelCase(q.Name)}{(q.Required ? "" : " = null")}");
                fwdArgs.Add(ToCamelCase(q.Name));
            }
            if (op.IsEventuallyConsistent)
            {
                fwdParams.Add($"ConsistencyOptions<{(op.IsVoidResponse ? "object" : op.ResponseTypeName)}>? consistency = null");
                fwdArgs.Add("consistency");
            }
            fwdParams.Add("CancellationToken ct = default");
            fwdArgs.Add("ct");

            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// Overload without a request body. Sends no request body.");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine($"    public {returnType} {op.OperationId}Async({string.Join(", ", fwdParams)}) =>");
            sb.AppendLine($"        {op.OperationId}Async({string.Join(", ", fwdArgs)});");
            sb.AppendLine();
        }
    }

    /// <summary>
    /// Returns true if a C# type string represents a reference type that needs a null-forgiving
    /// initializer (= null!;) to avoid CS8618 warnings.
    /// </summary>
    private static bool IsReferenceType(string csharpType, OpenApiDocument? doc, HashSet<string>? inlineEnumTypeNames = null)
    {
        if (csharpType.EndsWith('?'))
            return false;
        // Known value types
        if (csharpType is "int" or "long" or "double" or "float" or "bool"
            or "DateTimeOffset" or "DateOnly" or "byte" or "short")
            return false;
        // Known reference types
        if (csharpType is "string" or "object" or "byte[]"
            || csharpType.StartsWith("List<", StringComparison.Ordinal)
            || csharpType.StartsWith("Dictionary<", StringComparison.Ordinal))
            return true;
        // Inline enums are value types (O(1) HashSet lookup)
        if (inlineEnumTypeNames != null && inlineEnumTypeNames.Contains(csharpType))
            return false;
        // Check if it's an enum or domain struct (value type) in the spec
        if (doc?.Components?.Schemas != null)
        {
            foreach (var (name, schema) in doc.Components.Schemas)
            {
                if (SanitizeTypeName(name) != csharpType)
                    continue;
                // Enums are value types
                if (schema.Enum?.Count > 0 && SchemaTypeName(schema) == "string")
                    return false;
                // Domain key structs (primitive wrappers) are value types
                if (IsPrimitiveSchemaResolved(schema, doc))
                    return false;
                // Everything else is a class (reference type)
                return true;
            }
        }
        // Unknown type — assume reference type to be safe
        return true;
    }

    /// <summary>
    /// Returns true if the schema is a primitive scalar (string, integer, number, boolean)
    /// with no object properties — i.e. it should map to a strongly-typed wrapper, not a class.
    /// </summary>
    private static bool IsPrimitiveSchema(IOpenApiSchema schema) =>
        SchemaTypeName(schema) is "string" or "integer" or "number" or "boolean"
        && (schema.Properties == null || schema.Properties.Count == 0)
        && (schema.Enum == null || schema.Enum.Count == 0);

    /// <summary>
    /// Returns true if the schema (or its allOf base) is a primitive scalar,
    /// resolving through allOf composition (e.g. AuditLogKey → allOf[LongKey] → string).
    /// </summary>
    private static bool IsPrimitiveSchemaResolved(IOpenApiSchema schema, OpenApiDocument doc) =>
        IsPrimitiveSchemaResolved(schema, doc, new HashSet<string>(StringComparer.Ordinal));

    private static bool IsPrimitiveSchemaResolved(IOpenApiSchema schema, OpenApiDocument doc, HashSet<string> visited)
    {
        if (IsPrimitiveSchema(schema))
            return true;
        // A pure wrapper (no own properties) is primitive iff every allOf fragment
        // resolves — transitively — to a primitive. A fragment may itself be an
        // allOf wrapper, so recurse rather than checking only one level.
        if (schema.AllOf is { Count: > 0 } && (schema.Properties == null || schema.Properties.Count == 0))
        {
            foreach (var fragment in schema.AllOf)
            {
                var refId = GetRefId(fragment);
                var resolved = fragment;
                if (refId != null)
                {
                    if (!visited.Add(refId))
                        continue; // already proven primitive on this path
                    if (doc.Components?.Schemas != null
                        && doc.Components.Schemas.TryGetValue(refId, out var refSchema))
                        resolved = refSchema;
                }
                if (!IsPrimitiveSchemaResolved(resolved, doc, visited))
                    return false;
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// Extracts constraints (pattern, minLength, maxLength) from a schema,
    /// resolving through allOf composition.
    /// </summary>
    private static (string? pattern, int? minLength, int? maxLength) GetConstraints(IOpenApiSchema schema, OpenApiDocument doc)
    {
        string? pattern = schema.Pattern;
        int? minLength = schema.MinLength > 0 ? schema.MinLength : null;
        int? maxLength = schema.MaxLength > 0 ? schema.MaxLength : null;

        // Walk the allOf composition transitively (first writer wins): a key may
        // wrap another key that itself wraps the constrained primitive — e.g.
        // ProcessInstanceKeyExactMatch → ProcessInstanceKey → LongKey, where only
        // LongKey carries the pattern/length bounds.
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Walk(IOpenApiSchema s)
        {
            foreach (var allOf in s.AllOf ?? [])
            {
                var refId = GetRefId(allOf);
                var resolved = allOf;
                if (refId != null)
                {
                    if (!visited.Add(refId))
                        continue;
                    if (doc.Components?.Schemas != null
                        && doc.Components.Schemas.TryGetValue(refId, out var refSchema))
                        resolved = refSchema;
                }
                pattern ??= resolved.Pattern;
                minLength ??= resolved.MinLength > 0 ? resolved.MinLength : null;
                maxLength ??= resolved.MaxLength > 0 ? resolved.MaxLength : null;
                Walk(resolved);
            }
        }
        Walk(schema);
        return (pattern, minLength, maxLength);
    }

    // Type mapping
    internal static string MapType(IOpenApiSchema? schema, OpenApiDocument? doc = null)
    {
        if (schema == null)
            return "object";
        // x-clearable date-time (directly, by $ref, or via a single-element allOf): the
        // empty-string clear is modelled on the owning class, the value stays a date.
        if (doc != null && TryMapClearableDateTime(schema, doc))
            return "DateTimeOffset";
        // $ref to a named schema — resolve array-type schemas inline as List<ItemType>
        if (GetRefId(schema) != null)
        {
            if (doc != null
                && doc.Components?.Schemas != null
                && doc.Components.Schemas.TryGetValue(GetRefId(schema)!, out var resolved)
                && SchemaTypeName(resolved) == "array")
            {
                return $"List<{MapType(resolved.Items, doc)}>";
            }

            return SanitizeTypeName(GetRefId(schema)!);
        }

        // allOf with a single $ref (common pattern: allOf: [{$ref: "..."}] + description overlay)
        if (schema.AllOf is { Count: > 0 } && SchemaTypeName(schema) == null)
        {
            var refFragment = schema.AllOf.FirstOrDefault(a => GetRefId(a) != null);
            if (refFragment != null)
                return MapType(refFragment, doc);
        }

        // A primitive `type` overlay next to allOf: [$ref → composite (typeless oneOf/anyOf)]
        // must not shadow the reference: the composite (e.g. a *FilterProperty) is the real
        // shape, and mapping to the overlay primitive loses its advanced-filter form.
        if (schema.AllOf is { Count: > 0 } && doc?.Components?.Schemas != null)
        {
            foreach (var fragment in schema.AllOf)
            {
                var refId = GetRefId(fragment);
                if (refId != null
                    && doc.Components.Schemas.TryGetValue(refId, out var target)
                    && SchemaTypeName(target) == null
                    && ((target.OneOf?.Count ?? 0) > 0 || (target.AnyOf?.Count ?? 0) > 0))
                {
                    return SanitizeTypeName(refId);
                }
            }
        }

        return MapPrimitiveType(schema, doc);
    }

    private static string MapPrimitiveType(IOpenApiSchema schema, OpenApiDocument? doc = null)
    {
        return SchemaTypeName(schema) switch
        {
            "string" when schema.Format == "date-time" => "DateTimeOffset",
            "string" when schema.Format == "date" => "DateOnly",
            "string" when schema.Format == "binary" => "byte[]",
            "string" => "string",
            "integer" when schema.Format == "int64" => "long",
            "integer" => "int",
            "number" when schema.Format == "double" => "double",
            "number" when schema.Format == "float" => "float",
            "number" => "double",
            "boolean" => "bool",
            "array" => $"List<{MapType(schema.Items, doc)}>",
            "object" when schema.AdditionalProperties != null => $"Dictionary<string, {MapType(schema.AdditionalProperties, doc)}>",
            "object" when doc != null && schema.Properties?.Count > 0 => FindMatchingComponentSchema(doc, schema) ?? "object",
            "object" => "object",
            _ => "object",
        };
    }

    /// <summary>
    /// When an inline object schema has properties, try to find a component schema
    /// that is structurally equivalent: same property names, property types,
    /// formats, enum value sets and required set (compared recursively). This handles
    /// cases where the spec uses inline definitions instead of $ref for schemas that
    /// match existing components. If more than one component matches, the match is
    /// ambiguous and <c>null</c> is returned rather than silently picking the first
    /// (issue #257).
    /// </summary>
    private static string? FindMatchingComponentSchema(OpenApiDocument doc, IOpenApiSchema inlineSchema)
    {
        if (inlineSchema.Properties == null || inlineSchema.Properties.Count == 0)
            return null;

        var schemas = doc.Components?.Schemas;
        if (schemas == null)
            return null;

        string? match = null;
        foreach (var (name, componentSchema) in schemas)
        {
            if (componentSchema.Properties == null || componentSchema.Properties.Count == 0)
                continue;
            if (!SchemasStructurallyEqual(componentSchema, inlineSchema, 0))
                continue;
            if (match != null)
                return null; // ambiguous
            match = SanitizeTypeName(name);
        }
        return match;
    }

    private static bool SchemasStructurallyEqual(IOpenApiSchema? a, IOpenApiSchema? b, int depth)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a == null || b == null)
            return false;
        if (depth > 16)
            return false; // cannot prove equivalence of unexamined subtrees: fail closed
        if (a is OpenApiSchemaReference ra && b is OpenApiSchemaReference rb
            && ra.Reference?.Id != null && ra.Reference.Id == rb.Reference?.Id)
            return true;
        // A reference maps to its own named generated type (domain struct, union, ...), so
        // two schemas that reference different components - or a reference vs. an inline
        // schema - never generate the same type, whatever their shapes. Fail closed.
        if (GetRefId(a) != GetRefId(b))
            return false;

        if (SchemaTypeName(a) != SchemaTypeName(b) || a.Type != b.Type
            || IsNullable(a) != IsNullable(b) || a.Format != b.Format)
            return false;

        // Constraints and extensions that change the generated API or validation.
        if (a.Pattern != b.Pattern || a.MinLength != b.MinLength || a.MaxLength != b.MaxLength
            || a.Minimum != b.Minimum || a.Maximum != b.Maximum
            || a.ExclusiveMinimum != b.ExclusiveMinimum || a.ExclusiveMaximum != b.ExclusiveMaximum
            || a.MinItems != b.MinItems || a.MaxItems != b.MaxItems
            || HasClearableMarker(a) != HasClearableMarker(b))
            return false;

        if (!DiscriminatorEqual(a.Discriminator, b.Discriminator))
            return false;

        var enumA = (a.Enum ?? []).Select(e => e?.ToJsonString()).ToHashSet();
        var enumB = (b.Enum ?? []).Select(e => e?.ToJsonString()).ToHashSet();
        if (!enumA.SetEquals(enumB))
            return false;

        var reqA = a.Required ?? new HashSet<string>();
        var reqB = b.Required ?? new HashSet<string>();
        if (!reqA.ToHashSet().SetEquals(reqB))
            return false;

        var propsA = a.Properties ?? new Dictionary<string, IOpenApiSchema>();
        var propsB = b.Properties ?? new Dictionary<string, IOpenApiSchema>();
        if (propsA.Count != propsB.Count)
            return false;
        foreach (var (key, pa) in propsA)
        {
            if (!propsB.TryGetValue(key, out var pb) || !SchemasStructurallyEqual(pa, pb, depth + 1))
                return false;
        }

        if (!SchemasStructurallyEqual(a.Items, b.Items, depth + 1) && (a.Items != null || b.Items != null))
            return false;

        if (!SchemasStructurallyEqual(a.AdditionalProperties, b.AdditionalProperties, depth + 1)
            && (a.AdditionalProperties != null || b.AdditionalProperties != null))
            return false;

        if (!CompositionEqual(a.AllOf, b.AllOf, depth) || !CompositionEqual(a.OneOf, b.OneOf, depth)
            || !CompositionEqual(a.AnyOf, b.AnyOf, depth))
            return false;

        return true;
    }

    private static bool DiscriminatorEqual(OpenApiDiscriminator? a, OpenApiDiscriminator? b)
    {
        if (a == null || b == null)
            return a == null && b == null;
        if (a.PropertyName != b.PropertyName)
            return false;
        var ma = a.Mapping ?? new Dictionary<string, OpenApiSchemaReference>();
        var mb = b.Mapping ?? new Dictionary<string, OpenApiSchemaReference>();
        if (ma.Count != mb.Count)
            return false;
        foreach (var (key, ta) in ma)
        {
            if (!mb.TryGetValue(key, out var tb) || ta?.Reference?.Id != tb?.Reference?.Id)
                return false;
        }
        return true;
    }

    private static bool CompositionEqual(IList<IOpenApiSchema>? a, IList<IOpenApiSchema>? b, int depth)
    {
        var ca = a?.Count ?? 0;
        var cb = b?.Count ?? 0;
        if (ca != cb)
            return false;
        for (var i = 0; i < ca; i++)
        {
            if (!SchemasStructurallyEqual(a![i], b![i], depth + 1))
                return false;
        }
        return true;
    }

    internal static string SanitizeTypeName(string name)
    {
        // Handle names like "ProcessInstance" → "ProcessInstance"
        // Handle names with special chars
        var stripped = name
            .Replace("XML", "Xml")
            .Replace("-", "")
            .Replace(".", "")
            .Replace("$", "")
            .Replace(" ", "");
        // Final safety net: even if a future spec name slips a character past
        // the strip set, SafeCSharpIdentifier guarantees a valid C# identifier.
        return SafeEmit.SafeCSharpIdentifier(stripped);
    }

    /// <summary>
    /// Returns the C# type of the optional tenantId property if present, or null if not.
    /// Used to determine the SetDefaultTenantId implementation.
    /// </summary>
    private static (string CSharpType, bool IsBrandedKey)? GetOptionalTenantIdInfo(IOpenApiSchema schema, OpenApiDocument? doc = null)
    {
        // Collect all properties including allOf composition (transitively — see
        // FlattenAllOf).
        var properties = new Dictionary<string, IOpenApiSchema>(
            schema.Properties ?? new Dictionary<string, IOpenApiSchema>());
        var required = new HashSet<string>(
            schema.Required ?? new HashSet<string>());
        FlattenAllOf(schema, doc, properties, required);

        if (!properties.TryGetValue("tenantId", out var tenantProp))
            return null;
        if (required.Contains("tenantId"))
            return null;

        var mappedType = MapType(tenantProp);
        // Only support plain string or branded TenantId key — not complex filter types
        if (mappedType != "string" && mappedType != "TenantId")
            return null;
        var isBranded = mappedType == "TenantId";
        return (mappedType, isBranded);
    }

    /// <summary>
    /// Returns the C# element type of the optional <c>tenantIds</c> array
    /// property if present (and not in the schema's required set), or null
    /// otherwise. Used to determine the <see cref="Camunda.Orchestration.Sdk.ITenantIdsSettable"/>
    /// implementation. See issue camunda/orchestration-cluster-api-csharp#123.
    /// </summary>
    private static (string ItemCSharpType, bool IsBrandedKey)? GetOptionalTenantIdsInfo(IOpenApiSchema schema, OpenApiDocument? doc = null)
    {
        // Mirror the all-variant tenantIds semantics: when the schema is a
        // oneOf/anyOf, every variant must agree on the same optional tenantIds
        // item type. Otherwise the operation-level injection (which IS
        // variant-aware) would emit a SetDefaultTenantIds call against a
        // wrapper class whose variants didn't implement ITenantIdsSettable
        // consistently, making the injection a no-op or inconsistent.
        var variants = schema.OneOf?.Count > 0 ? schema.OneOf : (schema.AnyOf?.Count > 0 ? schema.AnyOf : null);
        if (variants is { Count: > 0 })
        {
            (string ItemCSharpType, bool IsBrandedKey)? agreed = null;
            foreach (var v in variants)
            {
                var resolvedVariant = GetRefId(v) != null
                    && doc?.Components?.Schemas != null
                    && doc.Components.Schemas.TryGetValue(GetRefId(v)!, out var r)
                    ? r
                    : v;
                var info = GetOptionalTenantIdsInfo(resolvedVariant, doc);
                if (info == null)
                    return null;
                if (agreed == null)
                    agreed = info;
                else if (agreed.Value.ItemCSharpType != info.Value.ItemCSharpType
                    || agreed.Value.IsBrandedKey != info.Value.IsBrandedKey)
                    return null;
            }
            return agreed;
        }

        var properties = new Dictionary<string, IOpenApiSchema>(
            schema.Properties ?? new Dictionary<string, IOpenApiSchema>());
        var required = new HashSet<string>(
            schema.Required ?? new HashSet<string>());
        // Resolve and flatten allOf transitively — see FlattenAllOf.
        FlattenAllOf(schema, doc, properties, required);

        if (!properties.TryGetValue("tenantIds", out var tenantIdsProp))
            return null;
        if (required.Contains("tenantIds"))
            return null;
        if (SchemaTypeName(tenantIdsProp) != "array" || tenantIdsProp.Items == null)
            return null;

        var itemType = MapType(tenantIdsProp.Items, doc);
        // Only support a branded TenantId or plain string element type.
        if (itemType != "string" && itemType != "TenantId")
            return null;
        return (itemType, itemType == "TenantId");
    }

    /// <summary>
    /// Detects a sibling tenant-filter enum property (e.g. <c>tenantFilter</c> on
    /// <c>JobActivationRequest</c>) on a schema that also carries an optional
    /// <c>tenantIds</c> array. When the caller selects a strategy other than
    /// <c>PROVIDED</c>, the server derives the tenant set from the authenticated
    /// principal and ignores the body's tenant IDs — so the default-tenant
    /// injection emitted by <c>SetDefaultTenantIds</c> must stand down.
    ///
    /// Returns the C# property name, the enum type name, and the <c>PROVIDED</c>
    /// member name, or <c>null</c> when the schema has no such property (in which
    /// case injection is unconditional, as before).
    /// </summary>
    private static (string PropertyName, string EnumTypeName, string ProvidedMember)? GetTenantFilterGuardInfo(IOpenApiSchema schema, OpenApiDocument? doc = null)
    {
        // Mirror GetOptionalTenantIdsInfo: for a oneOf/anyOf, every variant must
        // agree, otherwise the guard would apply inconsistently across variants.
        var variants = schema.OneOf?.Count > 0 ? schema.OneOf : (schema.AnyOf?.Count > 0 ? schema.AnyOf : null);
        if (variants is { Count: > 0 })
        {
            (string PropertyName, string EnumTypeName, string ProvidedMember)? agreed = null;
            foreach (var v in variants)
            {
                var resolvedVariant = GetRefId(v) != null
                    && doc?.Components?.Schemas != null
                    && doc.Components.Schemas.TryGetValue(GetRefId(v)!, out var r)
                    ? r
                    : v;
                var info = GetTenantFilterGuardInfo(resolvedVariant, doc);
                if (info == null)
                    return null;
                if (agreed == null)
                    agreed = info;
                else if (agreed.Value != info.Value)
                    return null;
            }
            return agreed;
        }

        var properties = new Dictionary<string, IOpenApiSchema>(
            schema.Properties ?? new Dictionary<string, IOpenApiSchema>());
        var required = new HashSet<string>(
            schema.Required ?? new HashSet<string>());
        FlattenAllOf(schema, doc, properties, required);

        if (!properties.TryGetValue("tenantFilter", out var tenantFilterProp))
            return null;

        // Unwrap the `allOf: [ $ref ]` wrapper the spec uses to attach a
        // description and default to a shared enum.
        var refId = GetRefId(tenantFilterProp)
            ?? (tenantFilterProp.AllOf?.Count == 1 ? GetRefId(tenantFilterProp.AllOf[0]) : null);
        if (refId == null || doc?.Components?.Schemas == null)
            return null;
        if (!doc.Components.Schemas.TryGetValue(refId, out var tenantFilterSchema))
            return null;
        if (SchemaTypeName(tenantFilterSchema) != "string" || !(tenantFilterSchema.Enum?.Count > 0))
            return null;

        // Only guard against an enum that actually models the "caller provided the
        // tenants" case — without it there is no safe member to compare against.
        var provided = EnumStringValues(tenantFilterSchema).FirstOrDefault(v => v == "PROVIDED");
        if (provided == null)
            return null;

        return (ToPascalCase("tenantFilter"), SanitizeTypeName(refId), ToPascalCase(provided));
    }

    /// <summary>
    /// Emits the SetDefaultTenantIds method implementation for ITenantIdsSettable.
    /// Mirrors <see cref="EmitSetDefaultTenantIdMethod"/> but for the plural
    /// array shape (e.g. JobActivationRequest.TenantIds).
    /// </summary>
    private static void EmitSetDefaultTenantIdsMethod(
        StringBuilder sb,
        (string ItemCSharpType, bool IsBrandedKey) info,
        (string PropertyName, string EnumTypeName, string ProvidedMember)? tenantFilterGuard = null)
    {
        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    public void SetDefaultTenantIds(string tenantId)");
        sb.AppendLine("    {");
        if (tenantFilterGuard is { } guard)
        {
            // A non-PROVIDED tenant filter means the server resolves the tenant set
            // itself (ASSIGNED = the authenticated principal's assigned tenants) and
            // ignores any tenantIds in the body, so injecting the default tenant would
            // only put a meaningless value on the wire. See issue #376.
            sb.AppendLine($"        if ({guard.PropertyName} != null && {guard.PropertyName} != {guard.EnumTypeName}.{guard.ProvidedMember})");
            sb.AppendLine("            return;");
        }
        sb.AppendLine("        if (TenantIds == null || TenantIds.Count == 0)");
        if (info.IsBrandedKey)
        {
            sb.AppendLine($"            TenantIds = new List<{info.ItemCSharpType}> {{ global::Camunda.Orchestration.Sdk.TenantId.AssumeExists(tenantId) }};");
        }
        else
        {
            sb.AppendLine($"            TenantIds = new List<{info.ItemCSharpType}> {{ tenantId }};");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary>
    /// Emits the SetDefaultTenantId method implementation for ITenantIdSettable.
    /// </summary>
    private static void EmitSetDefaultTenantIdMethod(StringBuilder sb, (string CSharpType, bool IsBrandedKey) info)
    {
        sb.AppendLine("    /// <inheritdoc />");
        if (info.IsBrandedKey)
        {
            sb.AppendLine("    public void SetDefaultTenantId(string tenantId) { TenantId ??= global::Camunda.Orchestration.Sdk.TenantId.AssumeExists(tenantId); }");
        }
        else
        {
            sb.AppendLine("    public void SetDefaultTenantId(string tenantId) { TenantId ??= tenantId; }");
        }
        sb.AppendLine();
    }

    internal static string SanitizeOperationId(string id)
    {
        var result = ToPascalCase(id.Replace("XML", "Xml"));
        return SafeEmit.SafeCSharpIdentifier(result);
    }

    internal static string ToPascalCase(string s)
    {
        var pascal = ToPascalCaseRaw(s);
        // Final safety net: ensure the result is a valid C# identifier even
        // if the input contained Unicode characters outside the ECMA-334
        // identifier classes (homoglyphs, bidi controls, etc.).
        return SafeEmit.SafeCSharpIdentifier(pascal);
    }

    private static string ToPascalCaseRaw(string s)
    {
        if (string.IsNullOrEmpty(s))
            return s;
        // Strip leading $ for identifiers like $eq, $like
        if (s.StartsWith('$'))
            s = s[1..];
        if (string.IsNullOrEmpty(s))
            return s;
        // Handle separators: dots, underscores, hyphens
        if (s.Contains('_') || s.Contains('-') || s.Contains('.'))
        {
            var parts = s.Split(['_', '-', '.'], StringSplitOptions.RemoveEmptyEntries);
            return string.Concat(parts.Select(p =>
                p.Length == 0 ? "" : char.ToUpperInvariant(p[0]) + p[1..]));
        }
        // Handle camelCase → PascalCase
        if (char.IsLower(s[0]))
            return char.ToUpperInvariant(s[0]) + s[1..];
        return s;
    }

    internal static string ToCamelCase(string s)
    {
        var pascal = ToPascalCase(s);
        if (string.IsNullOrEmpty(pascal))
            return pascal;
        return char.ToLowerInvariant(pascal[0]) + pascal[1..];
    }

    /// <summary>
    /// Formats a potentially multi-line string as XML doc comment lines,
    /// each prefixed with the given indent + "/// ". Each line is independently
    /// run through <see cref="SafeEmit.SafeXmlDocText"/> so the per-line output
    /// can never contain a Unicode line-terminator that would close the
    /// surrounding `///` comment.
    /// </summary>
    private static void AppendXmlDocLines(StringBuilder sb, string text, string indent = "    ")
    {
        // Split on physical newlines FIRST so each comment line is preserved.
        // Per-line escape strips XML metacharacters and Unicode line-terminators
        // (which would otherwise terminate the `///` comment per ECMA-334).
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            sb.AppendLine($"{indent}/// {SafeEmit.SafeXmlDocText(trimmed)}");
        }
    }

    /// <summary>
    /// Load operation-map.json and resolve each region reference to its code block.
    /// Returns a map of operationId → list of extracted code strings.
    /// </summary>
    private static Dictionary<string, List<string>> LoadOperationExamples(string examplesDir)
    {
        var result = new Dictionary<string, List<string>>();
        var mapPath = Path.Combine(examplesDir, "operation-map.json");
        if (!File.Exists(mapPath))
            return result;

        var json = File.ReadAllText(mapPath);
        var map = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        if (map == null)
            return result;

        foreach (var (opId, refs) in map)
        {
            var codes = new List<string>();
            foreach (var refEl in refs.EnumerateArray())
            {
                var file = refEl.GetProperty("file").GetString();
                var region = refEl.GetProperty("region").GetString();
                if (file == null || region == null)
                    continue;
                var code = ExtractRegion(Path.Combine(examplesDir, file), region);
                if (code != null)
                    codes.Add(code);
            }
            if (codes.Count > 0)
                result[opId] = codes;
        }

        return result;
    }

    /// <summary>
    /// Extract code between // &lt;RegionName&gt; and // &lt;/RegionName&gt; markers.
    /// </summary>
    private static string? ExtractRegion(string filePath, string regionName)
    {
        if (!File.Exists(filePath))
            return null;

        var lines = File.ReadAllLines(filePath);
        var capturing = false;
        var captured = new List<string>();
        var startTag = $"// <{regionName}>";
        var endTag = $"// </{regionName}>";

        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith(startTag, StringComparison.Ordinal))
            {
                capturing = true;
                continue;
            }
            if (line.TrimStart().StartsWith(endTag, StringComparison.Ordinal))
                break;
            if (capturing)
                captured.Add(line);
        }

        if (captured.Count == 0)
            return null;

        // Dedent: find minimum indentation of non-empty lines
        var nonEmpty = captured.Where(l => l.Trim().Length > 0).ToList();
        if (nonEmpty.Count > 0)
        {
            var minIndent = nonEmpty.Min(l => l.Length - l.TrimStart().Length);
            captured = captured.Select(l => l.Length >= minIndent ? l[minIndent..] : l).ToList();
        }

        // Trim leading/trailing blank lines
        while (captured.Count > 0 && string.IsNullOrWhiteSpace(captured[0]))
            captured.RemoveAt(0);
        while (captured.Count > 0 && string.IsNullOrWhiteSpace(captured[^1]))
            captured.RemoveAt(captured.Count - 1);

        return string.Join("\n", captured);
    }

    // ───────────────────────────────────────────────────────────────────────────
    // Microsoft.OpenApi 3.x interop helpers
    // ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the referenced component schema name if <paramref name="schema"/>
    /// is a <c>$ref</c> (an <see cref="OpenApiSchemaReference"/>), or null when
    /// the schema is inline.
    /// </summary>
    private static string? GetRefId(IOpenApiSchema? schema) =>
        (schema as OpenApiSchemaReference)?.Reference?.Id;

    /// <summary>
    /// Flattens a schema's <c>allOf</c> composition into <paramref name="properties"/>
    /// and <paramref name="required"/>, resolving <c>$ref</c> entries against the
    /// document and recursing into nested <c>allOf</c>.
    ///
    /// Microsoft.OpenApi's reference proxy surfaces only a referenced schema's
    /// <em>direct</em> members, so a schema composed of another schema that is
    /// <em>itself</em> an <c>allOf</c> (e.g. <c>Filter → Fields → BaseFields</c>)
    /// would otherwise silently drop every transitively-inherited member — the
    /// exact shape of the orchestration-cluster filter schemas (issue #265).
    /// Flattening must therefore be transitive, not one level deep.
    ///
    /// First writer wins: properties pre-seeded by the caller (the schema's own
    /// declarations) take precedence, and among <c>allOf</c> entries the earliest
    /// contributor wins (via <see cref="IDictionary{TKey,TValue}.TryAdd"/>),
    /// preserving the behaviour of the per-site loops this consolidates.
    /// </summary>
    private static void FlattenAllOf(
        IOpenApiSchema schema,
        OpenApiDocument? doc,
        IDictionary<string, IOpenApiSchema> properties,
        ISet<string> required,
        HashSet<string>? visitedRefs = null)
    {
        visitedRefs ??= new HashSet<string>(StringComparer.Ordinal);
        foreach (var allOf in schema.AllOf ?? [])
        {
            var refId = GetRefId(allOf);
            var resolved = allOf;
            if (refId != null)
            {
                // Cycle guard: a component already merged on this path must not be
                // re-entered (self/mutual allOf references would otherwise recurse
                // without end).
                if (!visitedRefs.Add(refId))
                    continue;
                if (doc?.Components?.Schemas != null
                    && doc.Components.Schemas.TryGetValue(refId, out var refSchema))
                    resolved = refSchema;
            }

            if (resolved.Properties != null)
                foreach (var (propName, propSchema) in resolved.Properties)
                    properties.TryAdd(propName, propSchema);
            if (resolved.Required != null)
                foreach (var r in resolved.Required)
                    required.Add(r);

            // Recurse — the resolved schema may itself compose via allOf.
            FlattenAllOf(resolved, doc, properties, required, visitedRefs);
        }
    }

    /// <summary>
    /// OpenAPI requires every parameter to have a non-empty <c>name</c>. The v3
    /// model surfaces <see cref="IOpenApiParameter.Name"/> as nullable, so guard
    /// here rather than substituting <see cref="string.Empty"/> (which would
    /// silently emit invalid C# identifiers and broken path/query assembly).
    /// </summary>
    private static string RequireParameterName(IOpenApiParameter parameter, string? operationId)
    {
        if (string.IsNullOrEmpty(parameter.Name))
        {
            throw new InvalidOperationException(
                $"Parameter is missing a name on operation '{operationId ?? "<unknown>"}'. " +
                "OpenAPI requires every parameter to declare a non-empty 'name' — fix the spec.");
        }
        return parameter.Name;
    }

    /// <summary>
    /// Maps the v3 <see cref="JsonSchemaType"/> flag enum back to the legacy
    /// OpenAPI 3.0 string ("string", "integer", "number", "boolean", "array",
    /// "object"). The <c>"null"</c> bit (added by the v3 reader to model
    /// OpenAPI 3.0's <c>nullable: true</c>) is masked out so existing
    /// type-string comparisons remain stable. Returns null when the schema
    /// declares no type.
    /// </summary>
    internal static string? SchemaTypeName(IOpenApiSchema? schema)
    {
        if (schema?.Type is not { } t)
            return null;
        var nonNull = t & ~JsonSchemaType.Null;
        // More than one non-null type is a union. Microsoft.OpenApi 3.11+ folds a
        // oneOf/anyOf of primitive-only branches (e.g. oneOf: [string, number])
        // into such a multi-flag Type; treat it as untyped (object) as before,
        // rather than narrowing it to whichever flag is tested first.
        if (nonNull == 0 || (nonNull & (nonNull - 1)) != 0)
            return null;
        if (nonNull.HasFlag(JsonSchemaType.Object))
            return "object";
        if (nonNull.HasFlag(JsonSchemaType.Array))
            return "array";
        if (nonNull.HasFlag(JsonSchemaType.String))
            return "string";
        if (nonNull.HasFlag(JsonSchemaType.Integer))
            return "integer";
        if (nonNull.HasFlag(JsonSchemaType.Number))
            return "number";
        if (nonNull.HasFlag(JsonSchemaType.Boolean))
            return "boolean";
        return null;
    }

    /// <summary>
    /// True when the schema is nullable. v1's <c>OpenApiSchema.Nullable</c>
    /// (OpenAPI 3.0 <c>nullable: true</c>) is normalised by the v3 reader into
    /// the <see cref="JsonSchemaType.Null"/> bit on <see cref="IOpenApiSchema.Type"/>.
    /// <para>
    /// Microsoft.OpenApi 3.11+ discards <c>nullable: true</c> when the schema has
    /// no <c>type</c> (e.g. <c>nullable: true</c> + <c>allOf: [$ref]</c>), so
    /// <see cref="PreserveTypelessNullable"/> tags those schemas with
    /// <see cref="TypelessNullableExtension"/> before loading; it is honoured here too.
    /// </para>
    /// </summary>
    internal static bool IsNullable(IOpenApiSchema? schema) =>
        schema?.Type?.HasFlag(JsonSchemaType.Null) == true
        || schema?.Extensions?.ContainsKey(TypelessNullableExtension) == true;

    /// <summary>Generator-private marker for a typeless <c>nullable: true</c> schema.</summary>
    internal const string TypelessNullableExtension = "x-camunda-generator-nullable";

    /// <summary>
    /// Returns the spec as a stream in which every object carrying
    /// <c>nullable: true</c> without a <c>type</c> also carries
    /// <see cref="TypelessNullableExtension"/>, so the nullability survives loading.
    /// </summary>
    internal static MemoryStream PreserveTypelessNullable(string specJson)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(specJson);
        TagTypelessNullable(root);
        return new MemoryStream(Encoding.UTF8.GetBytes(root?.ToJsonString() ?? specJson));
    }

    private static void TagTypelessNullable(System.Text.Json.Nodes.JsonNode? node)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                if (obj["nullable"] is System.Text.Json.Nodes.JsonValue nv
                    && nv.TryGetValue<bool>(out var isNullable) && isNullable
                    && !obj.ContainsKey("type"))
                {
                    obj[TypelessNullableExtension] = true;
                }
                foreach (var (_, child) in obj.ToList())
                    TagTypelessNullable(child);
                break;
            case System.Text.Json.Nodes.JsonArray arr:
                foreach (var child in arr)
                    TagTypelessNullable(child);
                break;
        }
    }

    /// <summary>
    /// Enumerates string enum values declared on a schema. v1 surfaced these as
    /// <c>OpenApiString</c>; v3 stores them as <see cref="System.Text.Json.Nodes.JsonNode"/>.
    /// Non-string members are skipped — the generator only emits string enums.
    /// </summary>
    private static IEnumerable<string> EnumStringValues(IOpenApiSchema schema)
    {
        if (schema.Enum == null)
            yield break;
        foreach (var node in schema.Enum)
        {
            if (node is System.Text.Json.Nodes.JsonValue jv
                && jv.GetValueKind() == System.Text.Json.JsonValueKind.String
                && jv.TryGetValue<string>(out var s))
            {
                yield return s;
            }
        }
    }

    /// <summary>
    /// Data for a single inline string enum property discovered during the collection pass.
    /// </summary>
    internal sealed class InlineEnumEntry
    {
        public required string EnumTypeName { get; init; }
        public required IOpenApiSchema PropSchema { get; init; }
    }

    /// <summary>
    /// Scan all component schemas and inline schemas to find properties that are
    /// inline string enums (type: string + enum: [...] without a $ref).
    /// Returns a dictionary keyed by "{ParentTypeName}.{propName}" → InlineEnumEntry.
    /// </summary>
    private static Dictionary<string, InlineEnumEntry> CollectInlineEnums(
        OpenApiDocument doc, Dictionary<string, IOpenApiSchema> inlineSchemas)
    {
        var result = new Dictionary<string, InlineEnumEntry>(StringComparer.Ordinal);
        var emittedEnumNames = new HashSet<string>(StringComparer.Ordinal);

        void ScanProperties(string parentTypeName, IOpenApiSchema schema)
        {
            var properties = new Dictionary<string, IOpenApiSchema>(
                schema.Properties ?? new Dictionary<string, IOpenApiSchema>());
            var ignoredRequired = new HashSet<string>(StringComparer.Ordinal);

            // Also gather properties from allOf composition (transitively — see
            // FlattenAllOf).
            FlattenAllOf(schema, doc, properties, ignoredRequired);

            // Also scan oneOf variants for filter pattern schemas
            if (schema.OneOf is { Count: > 0 })
            {
                foreach (var oneOfVariant in schema.OneOf)
                {
                    var variantSchema = GetRefId(oneOfVariant) != null && doc.Components?.Schemas != null
                        && doc.Components.Schemas.TryGetValue(GetRefId(oneOfVariant)!, out var refSchema)
                        ? refSchema : oneOfVariant;
                    FlattenAllOf(variantSchema, doc, properties, ignoredRequired);
                }
            }

            foreach (var (propName, propSchema) in properties)
            {
                if (SchemaTypeName(propSchema) == "string"
                    && propSchema.Enum?.Count > 0
                    && GetRefId(propSchema) == null)
                {
                    var enumTypeName = parentTypeName + ToPascalCase(propName);
                    // Disambiguate if another property already claimed this enum name
                    var candidateName = enumTypeName;
                    var suffix = 2;
                    while (!emittedEnumNames.Add(candidateName))
                    {
                        candidateName = $"{enumTypeName}{suffix}";
                        suffix++;
                    }
                    var key = $"{parentTypeName}.{propName}";
                    result[key] = new InlineEnumEntry
                    {
                        EnumTypeName = candidateName,
                        PropSchema = propSchema,
                    };
                }
            }
        }

        if (doc.Components?.Schemas != null)
        {
            foreach (var (name, schema) in doc.Components.Schemas)
            {
                ScanProperties(SanitizeTypeName(name), schema);
            }
        }

        foreach (var (typeName, schema) in inlineSchemas)
        {
            ScanProperties(typeName, schema);
        }

        return result;
    }

    /// <summary>
    /// Emit a typed enum definition for an inline string enum property.
    /// Uses the same pattern as component-level enums: [JsonStringEnumConverter]
    /// attribute and [JsonPropertyName] on each member for wire format fidelity.
    /// </summary>
    private static void EmitInlineEnum(StringBuilder sb, string enumTypeName, IOpenApiSchema propSchema, EnumValueLedger enumLedger)
    {
        sb.AppendLine($"/// <summary>");
        AppendXmlDocLines(sb, propSchema.Description ?? enumTypeName, "");
        sb.AppendLine($"/// </summary>");
        sb.AppendLine($"[JsonConverter(typeof(JsonStringEnumConverter))]");
        sb.AppendLine($"public enum {enumTypeName}");
        sb.AppendLine("{");
        EmitEnumMembers(sb, enumTypeName, propSchema, enumLedger);
        sb.AppendLine("}");
        sb.AppendLine();
    }

    /// <summary>
    /// Emits the members of a string enum. Shared by component and inline enums so both
    /// mark deprecated members <c>[Obsolete]</c>. The spec metadata lists component schemas
    /// only, so <paramref name="metadataVersion"/> is null for inline enums and the
    /// deprecation is read from the schema's own <c>x-deprecated-enum-members</c>.
    /// </summary>
    private static void EmitEnumMembers(
        StringBuilder sb, string enumTypeName, IOpenApiSchema schema, EnumValueLedger enumLedger,
        Func<string, string?>? metadataVersion = null)
    {
        var deprecatedMembers = DeprecatedEnumMembers(schema);
        var wireValues = EnumStringValues(schema).ToList();
        var numbers = enumLedger.Assign(enumTypeName, wireValues);
        for (var i = 0; i < wireValues.Count; i++)
        {
            var e = wireValues[i];
            var deprecatedVersion = metadataVersion?.Invoke(e) ?? deprecatedMembers.GetValueOrDefault(e);
            if (deprecatedVersion != null)
            {
                sb.AppendLine($"    [Obsolete(\"Deprecated since {SafeEmit.SafeCSharpStringLiteral(deprecatedVersion)}\")]");
            }
            sb.AppendLine($"    [JsonPropertyName(\"{SafeEmit.SafeCSharpStringLiteral(e)}\")]");
            sb.AppendLine($"    {ToPascalCase(e)} = {numbers[i]},");
        }
    }

    /// <summary>
    /// Reads <c>x-deprecated-enum-members</c> from a schema: wire value → deprecatedInVersion.
    /// </summary>
    private static Dictionary<string, string> DeprecatedEnumMembers(IOpenApiSchema schema)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (schema.Extensions?.TryGetValue("x-deprecated-enum-members", out var extension) == true
            && extension is JsonNodeExtension { Node: System.Text.Json.Nodes.JsonArray members })
        {
            foreach (var member in members)
            {
                result[member!["name"]!.GetValue<string>()] = member["deprecatedInVersion"]!.GetValue<string>();
            }
        }
        return result;
    }

    /// <summary>
    /// Resolves the C# type for a property, checking the inline enum dictionary first.
    /// Falls back to <see cref="MapType"/> for non-enum properties.
    /// </summary>
    private static string ResolvePropertyType(
        IOpenApiSchema propSchema, OpenApiDocument? doc,
        Dictionary<string, InlineEnumEntry>? inlineEnums,
        string parentTypeName, string propName)
    {
        if (inlineEnums != null)
        {
            var key = $"{parentTypeName}.{propName}";
            if (inlineEnums.TryGetValue(key, out var entry))
                return entry.EnumTypeName;
        }
        return MapType(propSchema, doc);
    }
}

internal sealed class OperationMeta
{
    public required string OperationId { get; init; }
    public required string OriginalOperationId { get; init; }
    public required HttpMethod Verb { get; init; }
    public required string Path { get; init; }
    public required List<ParamMeta> PathParams { get; init; }
    public required List<ParamMeta> QueryParams { get; init; }
    public required bool HasBody { get; init; }
    public required bool IsMultipart { get; init; }
    public string? BodyTypeName { get; init; }

    /// <summary>
    /// True when the spec declares the request body optional
    /// (<c>requestBody.required: false</c>). Optional bodies are emitted as
    /// nullable parameters with a <c>null</c> default so callers can omit
    /// them, mirroring the JS SDK's <c>body?: T</c> (issue #469).
    /// </summary>
    public required bool IsBodyOptional { get; init; }

    /// <summary>
    /// True when the request body declares JSON content but no media type
    /// carries a schema (e.g. <c>cancelBatchOperation</c>). The JS SDK types
    /// these as <c>body?: unknown</c> and sends <c>{}</c> when the caller
    /// omits the body. The generator emits two overloads: a required
    /// <c>object body</c> overload and a no-body overload (preserving the
    /// original <c>(..., CancellationToken ct = default)</c> signature) that
    /// sends an empty JSON object. A required body avoids an optional
    /// <c>object? body = null</c> silently capturing a positional
    /// <c>CancellationToken</c> (issue #469).
    /// </summary>
    public required bool HasSchemalessBody { get; init; }
    public required string ResponseTypeName { get; init; }
    public required bool IsVoidResponse { get; init; }
    public required bool IsEventuallyConsistent { get; init; }
    public string? Summary { get; init; }
    public string? Description { get; init; }
    public required List<string> Tags { get; init; }
    public required bool IsExemptFromBackpressure { get; init; }
    public required bool HasOptionalTenantIdInBody { get; init; }
    public required bool HasOptionalTenantIdsInBody { get; init; }
    public required bool IsBinaryResponse { get; init; }
    public required bool UsesRootServer { get; init; }
}

internal readonly record struct ParamMeta(string Name, string Type, bool Required);
