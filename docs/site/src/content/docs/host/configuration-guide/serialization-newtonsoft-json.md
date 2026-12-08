---
title: Newtonsoft.Json serialization in Orleans
description: Configure Orleans to serialize and copy selected types using Newtonsoft.Json.
ms.topic: how-to
uid: orleans-serialization-newtonsoft-json
---

# Newtonsoft.Json serialization in Orleans

Use the Newtonsoft.Json integration to serialize and copy selected types in grain calls using your existing JSON contracts and converters.

## Install the serializer package

```dotnetcli
dotnet add package Microsoft.Orleans.Serialization.NewtonsoftJson
```

## Configure Newtonsoft.Json

Register <xref:Orleans.Serialization.SerializationHostingExtensions.AddNewtonsoftJsonSerializer*> through the <xref:Orleans.Hosting.ISiloBuilder> services. The following example selects types whose namespace starts with `Example.Namespace`:

:::code language="csharp" source="snippets/serialization/TypeNameResolutionExamples.cs" id="configure_newtonsoft_json":::

The `isSupported` delegate selects types for both serialization and deep copying. Pass `jsonSerializerSettings` to configure `JsonSerializerSettings`, including converters and other contract settings.

Apply matching registrations and JSON settings on every silo and client that exchanges these types. For types marked with <xref:Orleans.GenerateSerializerAttribute>, Orleans prefers the generated serializer.

## Type authorization and contracts

Orleans wraps each delegated JSON payload with its wire metadata, including the runtime type. Configure [type-name authorization](serialization-configuration.md#authorize-type-name-resolution) for the application types you trust, and review [serialization security](../../security/serialization.md) when configuring JSON type handling.

For persistence configuration, see [Grain storage serializers](serialization.md#grain-storage-serializers).
