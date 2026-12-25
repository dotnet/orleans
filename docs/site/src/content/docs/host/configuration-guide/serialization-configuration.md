---
title: Serialization configuration in Orleans
description: Learn how to configure serialization in .NET Orleans.
ms.date: 08/10/2026
ms.topic: how-to
uid: orleans-serialization-configuration
---

# Serialization configuration in Orleans

Orleans provides serialization defaults and configuration APIs for selecting external serializers and authorizing type-name resolution. For grain storage, use <xref:Orleans.Storage.IGrainStorageSerializer> to configure a custom serializer.

## Configure external serializers

Configure each integration using its dedicated guide:

<a id="configure-orleans-to-use-newtonsoftjson"></a>
<a id="configure-orleans-to-use-systemtextjson"></a>

- [MessagePack serialization](serialization-messagepack.md)
- [Protocol Buffers serialization](serialization-protobuf.md)
- [System.Text.Json serialization](serialization-system-text-json.md)
- [Newtonsoft.Json serialization](serialization-newtonsoft-json.md)

Apply matching serializer registrations and options on every silo and client that exchanges those types. For a custom integration, see [Customize serialization](serialization-customization.md).

## Authorize type-name resolution

Registering an external serializer selects which codec can handle a value. It doesn't, by itself, authorize Orleans to resolve every CLR type name accepted by that serializer. Type-name resolution is a separate security boundary, and <xref:Orleans.Serialization.Configuration.TypeManifestOptions.AllowAllTypes?displayProperty=nameWithType> defaults to `false`.

This distinction is especially visible for polymorphic signatures such as `IReadOnlyList<TriggerRule>`, where `TriggerRule` is abstract and values are handled by `System.Text.Json`. Register the JSON serializer and explicitly trust the application type:

:::code language="csharp" source="../../snippets/compiled/Host/HostSnippets.cs" id="allow_type":::

<xref:Orleans.Serialization.Configuration.TypeManifestOptions.AddAllowedType*> uses Orleans' runtime type-name formatter, including for constructed and nested generic types. The <xref:Orleans.Serialization.Configuration.TypeManifestOptions.AllowedTypes> string set remains supported for compatibility and contains Orleans-formatted runtime type names. Prefer `AddAllowedType` instead of constructing those names manually.

If every type in an application assembly is trusted, allow the assembly instead:

:::code language="csharp" source="../../snippets/compiled/Host/HostSnippets.cs" id="allow_assembly":::

Assembly trust applies component by component. Constructed generic types require an authorized generic definition and approved arguments. Orleans uses manifest registrations, configured names, assembly trust, and filters to authorize the definition independently of its arguments. Assembly-qualified lookup resolves through the specified assembly, including CLR type forwarding.

For policy-based trust, register <xref:Orleans.Serialization.ITypeNameFilter> to evaluate names before Orleans loads the corresponding type:

:::code language="csharp" source="snippets/serialization/TypeNameResolutionExamples.cs" id="application_type_name_filter":::

Register the filter with dependency injection:

:::code language="csharp" source="snippets/serialization/TypeNameResolutionExamples.cs" id="register_type_name_filter":::

A filter returns `true` to allow, `false` to deny, or `null` when it has no opinion. Types explicitly added to `AllowedTypes` are authoritative. For other names, a denial from any `ITypeNameFilter` takes precedence over other type-name filters and assembly trust. <xref:Orleans.Serialization.ITypeFilter> provides a resolved-`Type` fallback when name-based checks have no affirmative result; a denial wins within that fallback. Both formatting and parsing apply these checks, including to constructed generic components and array element types.

An `ITypeFilter` can explicitly grant a particular closed generic type as a complete construction, including arguments for which filters have no opinion. Orleans still inspects every argument for denials, including arguments after an unknown argument.

As a compatibility escape hatch, you can disable the boundary:

:::code language="csharp" source="snippets/serialization/TypeNameResolutionExamples.cs" id="allow_all_types":::

> [!WARNING]
> `AllowAllTypes` bypasses type-name validation, including custom filters, and permits any resolvable type. Use it only when serialized input is fully trusted. Prefer allowing individual types or trusted assemblies.

For the full trust-boundary and data-validation guidance, see [serialization security](../../security/serialization.md).
