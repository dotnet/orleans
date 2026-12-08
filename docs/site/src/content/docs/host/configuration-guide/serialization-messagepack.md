---
title: MessagePack serialization in Orleans
description: Configure Orleans to serialize and copy selected types using MessagePack.
ms.topic: how-to
uid: orleans-serialization-messagepack
---

# MessagePack serialization in Orleans

Use the MessagePack integration to serialize and copy types with existing MessagePack contracts in grain calls. Orleans wraps the MessagePack payload with its own wire metadata, including the runtime type.

## When to use MessagePack

MessagePack is useful when your application already uses types annotated with `[MessagePackObject]` and `[Key]`. For most Orleans applications, the default Orleans serializer provides .NET type fidelity, object identity preservation, and automatic serializer generation. Compare payload size and performance using your application's types and workload.

## Install the MessagePack serializer package

```dotnetcli
dotnet add package Microsoft.Orleans.Serialization.MessagePack
```

## Configure MessagePack serialization

Register the integration using <xref:Orleans.Serialization.SerializationHostingExtensions.AddMessagePackSerializer*>:

:::code source="snippets/serialization/MessagePackExamples.cs" id="messagepack_basic_config":::

The `isSerializable` and `isCopyable` delegates select additional types for serialization and deep copying, respectively. By default, the codec also recognizes types annotated with `[MessagePackObject]`. <xref:Orleans.Serialization.MessagePackCodecOptions.IsSerializableType> and <xref:Orleans.Serialization.MessagePackCodecOptions.IsCopyableType> provide explicit decisions for types not selected by those delegates; a `null` result uses attribute-based selection.

Apply matching registrations and MessagePack options on every silo and client that exchanges these types. See [Authorize type-name resolution](serialization-configuration.md#authorize-type-name-resolution) for shared type authorization settings.

## MessagePackCodecOptions

Configure <xref:Orleans.Serialization.MessagePackCodecOptions> to control type selection and MessagePack options:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `SerializerOptions` | `MessagePackSerializerOptions` | `MessagePackSerializerOptions.Standard` | The MessagePack serializer options used for serialization and copying. |
| `AllowDataContractAttributes` | `bool` | `false` | Enables selection of types marked with `[DataContract]`. |
| `IsSerializableType` | `Func<Type, bool?>` | `null` | Determines whether a type is serialized by MessagePack. |
| `IsCopyableType` | `Func<Type, bool?>` | `null` | Determines whether a type is copied by MessagePack. |

### Example: Configure with options

:::code source="snippets/serialization/MessagePackExamples.cs" id="messagepack_with_options":::

## Define MessagePack types

Use MessagePack attributes to define your contracts:

:::code source="snippets/serialization/MessagePackExamples.cs" id="messagepack_type_definition":::

Use these types in grain interfaces:

:::code source="snippets/serialization/MessagePackExamples.cs" id="messagepack_grain_interface":::

MessagePack controls the representation and versioning of each delegated payload. Follow the [MessagePack for C# documentation](https://github.com/MessagePack-CSharp/MessagePack-CSharp) when evolving those contracts or configuring resolvers and security.
