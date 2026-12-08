namespace Orleans.Analyzers
{
    internal static class Constants
    {
        public const string SystemNamespace = "System";

        public const string GrainBaseFullyQualifiedName = "Orleans.Grain";
        public const string IAddressibleFullyQualifiedName = "Orleans.Runtime.IAddressable";
        public const string IGrainBaseFullyQualifiedName = "Orleans.IGrainBase";
        public const string IGrainFullyQualifiedName = "Orleans.IGrain";
        public const string ISystemTargetFullyQualifiedName = "Orleans.ISystemTarget";

        public const string AliasAttributeFullyQualifiedName = "Orleans.AliasAttribute";
        public const string IdAttributeFullyQualifiedName = "Orleans.IdAttribute";
        public const string GenerateSerializerAttributeFullyQualifiedName = "Orleans.GenerateSerializerAttribute";
        public const string GrainInterfaceTypeAttributeFullyQualifiedName = "Orleans.Runtime.GrainInterfaceTypeAttribute";
        public const string GrainTypeAttributeFullyQualifiedName = "Orleans.GrainTypeAttribute";
        public const string VersionAttributeFullyQualifiedName = "Orleans.CodeGeneration.VersionAttribute";

        public const string SerializableAttributeFullyQualifiedName = "System.SerializableAttribute";
        public const string NonSerializedAttributeFullyQualifiedName = "System.NonSerializedAttribute";
        public const string SerializerTransparentAttributeFullyQualifiedName = "Orleans.SerializerTransparentAttribute";
        public const string OrleansConstructorAttributeFullyQualifiedName = "Orleans.OrleansConstructorAttribute";
        public const string ActivatorUtilitiesConstructorAttributeFullyQualifiedName = "Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructorAttribute";
        public const string GenerateFieldIdsBuildProperty = "build_property.orleans_generatefieldids";

        public const string AliasAttributeSourceName = "global::Orleans.AliasAttribute";
        public const string IdAttributeSourceName = "global::Orleans.IdAttribute";
        public const string GenerateSerializerAttributeSourceName = "global::Orleans.GenerateSerializerAttribute";
        public const string NonSerializedAttributeSourceName = "global::System.NonSerializedAttribute";

        public const string OrleansContractsFileName = "OrleansContracts.txt";

        public static string GetDiagnosticHelpLink(string diagnosticId)
            => $"https://aka.ms/orleans/diagnostics#{diagnosticId.ToLowerInvariant()}";
    }
}
