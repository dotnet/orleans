---
title: Compile-time generated contexts
description: Register a closed graph of Orleans serialization types for NativeAOT.
ms.topic: how-to
---

# Compile-time generated contexts

A <xref:Orleans.Serialization.GeneratedContext> registers a closed graph of types with statically constructed Orleans codecs and deep copiers. Use a context when publishing a serialization component with NativeAOT on .NET 10 and later, so the native compiler can compile each required generic implementation.

## Declare the type graph

Apply <xref:Orleans.GeneratedContextTypeAttribute`1> to a top-level, non-generic partial class derived from `GeneratedContext`. Each attribute declares one closed type, using C# 11 or later. The compiler enforces closed attribute type arguments. Closed types nested in a root's generic arguments and array element types are explicit dependencies and receive factories when needed; built-in leaf codecs are included automatically. Other closed dependencies introduced by serialized model members must also be declared, so generated implementations are explicit and finite. A `List<Dictionary<string, int>>` root includes its nested dictionary type; a model member of that list type requires the list type to be declared.

Declare a context alongside the models whose closed graphs it provides. A model library exports that context, and applications register it using `AddGeneratedContext`. The library generates its factories with complete source information; consumers compile against its normal reference assembly and execute those factories from its implementation assembly. Applications can combine library contexts with their own contexts.

:::code language="csharp" source="snippets/serializer-contexts/SerializerContextExample.cs" id="serializer_context_declaration":::

Models use <xref:Orleans.GenerateSerializerAttribute> and stable <xref:Orleans.IdAttribute> member identifiers. Referenced assemblies provide generated codecs and copiers whose actual constructor metadata determines service construction. NativeAOT implementations use direct member access or static accessors; JIT applications also support generated dynamic accessors.

## Link library contexts

Apply <xref:Orleans.GeneratedContextImportAttribute`1> to include a library's context. The included context supplies its declared model roots and their complete serialization dependencies. A consumer can generate a local envelope or collection graph containing those roots while compiling against the library's normal reference assembly.

:::code language="csharp" source="snippets/serializer-contexts/ConsumerSerializerContextExample.cs" id="serializer_context_link":::

Register the consumer context. Its generated configuration includes the library context before registering the local graph:

:::code language="csharp" source="snippets/serializer-contexts/ConsumerSerializerContextExample.cs" id="serializer_context_link_usage":::

Included contexts declare exact closed roots, such as `DocumentationPayload<int>`. Add another root to the library context when consumers need another closed graph. Includes form an acyclic graph so that each supplied root has an owning context. Link chains supply roots transitively, and shared links configure each type-manifest provider key once. Model dependency cycles retain their serialization and copying support. Contexts require accessible parameterless construction. The generator reports `ORLEANS0115` for include cycles, invalid links, or graphs exceeding 1,024 contexts or 128 nested links.

The producer owns the complete dependency knowledge and generated factories. Private member IDs, copy policies, and service fields stay in that owning assembly. Local collection dependencies crossing an opaque link use statically closed holders to preserve recursive construction.

## Models requiring external code generation

Generating serializers for another assembly's raw models reads their implementation metadata, including private storage and record construction facts. Such model assemblies use `ProduceReferenceAssembly=false`, allowing normal project references to provide the required full metadata. Assemblies which generate and export their own contexts can produce reference assemblies.

An external model graph supplied without a linked context also requires full generated model, codec, and copier metadata. `ORLEANS0115` identifies an insufficient reference-only input. Prefer declaring that graph in the owning assembly and including its context.

Metadata discovery also follows generic arguments, array elements, implemented interfaces, and declaring types. It preserves accessible alias metadata independently of codec registration. Already visited types terminate finite metadata cycles. A metadata chain deeper than 128 dependencies produces `ORLEANS0115`; this limit bounds metadata traversal, not the number of explicitly declared closed factory registrations.

The supported graph includes primitive leaf codecs with parameterless construction, generated enums, `List<T>`, `Dictionary<TKey, TValue>`, nullable value types, and single-dimensional zero-based arrays. Generated models use default construction and an `object` base for classes. NativeAOT uses the existing model generator's direct-access and static-accessor support. Model hooks, custom activation, and additional collection families require their corresponding implementation support before being included in a context. The generator reports `ORLEANS0115` for an unsupported dependency. Native publication diagnoses referenced implementations which require unavailable runtime code generation.

### Declare closed dependencies

The generator checks each declared type's immediate codec and copier dependencies. A missing dependency produces `ORLEANS0115`, which identifies the closed type to add with another <xref:Orleans.GenerateSerializerContextAttribute`1> declaration. Declaring `Wrapper<int>` does not infer a member type such as `Wrapper<List<int>>`; declare both types when both are supported. This rule also supports finite cycles: declare each closed type in the cycle, and the generated factories connect them without discovering additional member types.

An unbounded definition such as `Node<T>` with a `Node<List<T>>` member has no finite closed graph. Declare only the concrete instantiations the application supports, and ensure their immediate dependencies are also declared. For example, declaring `Node<int>` and `Node<List<int>>` still requires `Node<List<List<int>>>` if the latter's member graph is needed; an unbounded chain cannot be fully registered by a finite context.

## Register and use the context

<xref:Orleans.Serialization.ServiceCollectionExtensions.AddGeneratedContext*> registers the normal <xref:Orleans.Serialization.Serializer> and <xref:Orleans.Serialization.DeepCopier> services. Resolution uses closed factories first, then registered implementation metadata and dependency injection. Repeated calls combine contexts. Duplicate closed registrations use the first registered implementation.

:::code language="csharp" source="snippets/serializer-contexts/SerializerContextExample.cs" id="serializer_context_usage":::

The context's closed serializer registrations seed the type names used during deserialization in the common type resolver's cache. <xref:Orleans.Serialization.Configuration.TypeManifestOptions.AddAllowedType*> authorizes formatted names, while additional names resolve through reflection when the application preserves their metadata. Type-name filters and component validation apply to both forms of resolution. Codecs and copiers preserve Orleans field identifiers, reference tracking, and deep-copy isolation. Object cycles and shared references retain their identity within the restored or copied graph.

Generated struct value serializers and field codecs share one canonical codec instance. Supported non-sealed models register their generated base-codec and base-copier contracts as aliases to the same concrete instances used for field serialization and deep copying. Closed generic models include the concrete array services requested by their generated implementations, while direct byte-array serialization and copying retain the optimized byte-array implementations.

## Dependency construction and concurrency

Generated factories construct known closed concrete codecs and copiers. Generated model code retains its concrete dependency fields. Recursive dependencies reuse partially constructed instances through the provider-specific, caller-aware service-resolution stack and statically closed holders. Dependency holders identify their provider before unwrapping, so dependency-injection-created callers retain the same ownership during recursive resolution. Constructors retain those references. Serialization, copying, activation, and optional shallow-copy queries run after construction completes. Optional copiers cache their completed shallow-copy result when first queried, and subsequent queries and copies reuse that per-instance result.

Each service provider caches one completed instance per implementation type. A transient construction scope on the caller-aware resolution stack owns pending services and typed cache indexes. It acquires the provider's cache lock when a closed factory joins and publishes the complete dependency graph after its outermost constructor succeeds. If construction fails, the scope discards the pending graph and releases its state; the next resolution constructs fresh dependencies, preserving previously completed services. A nested failure caught by a constructor is rethrown by the scope as the original error before publication. A factory cycle encountered before an instance is available faults the graph with guidance to use caller-aware generated-code helpers or statically closed holders for recursive constructor dependencies. Serializer sessions and copy contexts track each operation's reference identities independently.

Closed factories and metadata-based activation compose cyclic dependency graphs in the same resolution pipeline. Automatic services and cache entries created during a factory transaction participate in its publication and rollback. When a metadata constructor enters a closed factory, publication follows completion of that outer metadata constructor. Ordinary metadata activation resolves its dependency-injection services through the application's built provider before a closed factory joins the graph.

During construction, dependencies resolve through provider-owned serialization contracts, metadata-registered implementations, and explicit closed factories registered with <xref:Orleans.Serialization.Configuration.TypeManifestOptions.AddSerializerService*>. Generated model constructors can compose registered collection codecs and copiers with closed element factories in the same graph. Register a shared instance using a factory which returns the captured instance, or provide a closed constructor factory which supplies its external dependencies explicitly. This keeps each pending graph's dependencies stable even when the application builds multiple service providers from a mutable service collection. External dependency-injection lookups during construction produce this registration guidance and fault the pending graph. Outside construction, the service facade delegates ordinary and keyed lookups to the application's built service provider, preserving its registration snapshot, selection rules, and lifetimes.

Reflection-based activation uses constructors preserved by generated manifests, annotated manual registrations, or typed generated dependencies. NativeAOT can materialize a generic implementation when its closed native code is rooted. Context factories make those instantiations visible to the compiler. Forward value-type holders required before ordinary metadata constructors allocate their callers use statically closed constructor or dependency-injection factories. A runtime request for an unavailable native instantiation produces registration guidance; add its closed graph to a context or supply closed factories.

## Diagnose unsupported input

### Serializer initialization and interface collections

For strict NativeAOT publication, initialize the serializer using `AddGeneratedContext` with the supported closed type graph described above. <xref:Orleans.Serialization.ServiceCollectionExtensions.AddSerializer*> enables automatic assembly discovery and generalized codecs; native publication analyzes those additional paths, including their runtime activation and metadata requirements. Calling both registration methods combines those paths with the context's closed factories.

The interface collection resolver maps a recognized codec type to the closed collection interface already present in its base-type metadata. NativeAOT can resolve this metadata for rooted codec types while preserving the existing collection aliases and wire representation. A context root or model member declared as an interface collection produces `ORLEANS0115`, identifying that dependency and listing the supported concrete collection shapes. Declare supported concrete collections in the context graph and register every concrete type used at runtime.

`ORLEANS0114` identifies an invalid context declaration. `ORLEANS0115` identifies the unsupported closed type and the required change. Declare every concrete type which can occur in the supported runtime graph, including types introduced through additional roots.

<xref:Orleans.Serialization.CodecNotFoundException> identifies an unregistered runtime type or serialization service. Register its closed graph before requesting serialization or copying.

The generated dictionary registration serializes dictionaries using `EqualityComparer<TKey>.Default`. A custom comparer in a value or serialized payload produces `NotSupportedException`. Applications with custom comparer requirements can register a comparer-aware closed codec through <xref:Orleans.Serialization.Configuration.TypeManifestOptions.AddSerializer*>.

Register that codec and copier before the context so they become the selected implementations. Collection factories bind their element dependencies to the selected per-type registrations, preserving the same comparer behavior for a root dictionary and for dictionaries inside a list. Context-first registration retains the context's default-comparer implementation for both paths.

For a NativeAOT executable, enable native publication:

:::code language="xml" source="snippets/serializer-contexts/NativeContextPublish.props" id="serializer_context_native_publish":::

Import these properties into the executable project and register a context using `AddGeneratedContext`. JIT and NativeAOT applications use the same generated-first resolution pipeline. Register the complete graph used by the application so each required codec, copier, and native generic implementation is available.

Keep trim and AOT warnings as errors. The repository's centralized native smoke matrix exercises the strict `Contexts`, `Factories`, and `InterfaceCollections` scenarios on .NET 10, including closed metadata activation, rooted generic materialization, interface collection codec metadata, and reflection type lookup alongside generated registrations.
