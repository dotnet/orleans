---
title: System.Text.Json serialization in Orleans
description: Configure Orleans to serialize and copy selected types using System.Text.Json.
ms.topic: how-to
uid: orleans-serialization-system-text-json
---

# System.Text.Json serialization in Orleans

Use the System.Text.Json integration to serialize and copy selected types in grain calls using your JSON contracts and converters.

## Install the serializer package

```dotnetcli
dotnet add package Microsoft.Orleans.Serialization.SystemTextJson
```

## Configure System.Text.Json

Register <xref:Orleans.Serialization.SerializationHostingExtensions.AddJsonSerializer*> through the <xref:Orleans.Hosting.ISiloBuilder> services. The following example selects types whose namespace starts with `Example.Namespace`:

:::code language="csharp" source="snippets/serialization/TypeNameResolutionExamples.cs" id="configure_system_text_json":::

The `isSupported` delegate selects types for both serialization and deep copying. Pass `jsonSerializerOptions` to configure <xref:System.Text.Json.JsonSerializerOptions>, including converters and polymorphism settings for your contracts.

Apply matching registrations and JSON options on every silo and client that exchanges these types. For types marked with <xref:Orleans.GenerateSerializerAttribute>, Orleans prefers the generated serializer.

## Type authorization and contracts

Orleans wraps each delegated JSON payload with its wire metadata, including the runtime type. Configure [type-name authorization](serialization-configuration.md#authorize-type-name-resolution) for the application types you trust, and follow the [System.Text.Json documentation](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/overview) for JSON contract behavior.

For persistence configuration, see [Grain storage serializers](serialization.md#grain-storage-serializers).
