using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Orleans.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class IdClashAttributeAnalyzer : DiagnosticAnalyzer
{
    private readonly record struct AliasBag(string Name, Location Location);

    public const string RuleId = "ORLEANS0012";

    private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
       id: RuleId,
       category: "Usage",
       defaultSeverity: DiagnosticSeverity.Error,
       isEnabledByDefault: true,
       title: new LocalizableResourceString(nameof(Resources.IdClashDetectedTitle), Resources.ResourceManager, typeof(Resources)),
       messageFormat: new LocalizableResourceString(nameof(Resources.IdClashDetectedMessageFormat), Resources.ResourceManager, typeof(Resources)),
       description: new LocalizableResourceString(nameof(Resources.IdClashDetectedDescription), Resources.ResourceManager, typeof(Resources)),
       helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId));

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(context =>
        {
            var generateSerializerAttribute = context.Compilation.GetTypeByMetadataName(Constants.GenerateSerializerAttributeFullyQualifiedName);
            var idAttribute = context.Compilation.GetTypeByMetadataName(Constants.IdAttributeFullyQualifiedName);
            if (generateSerializerAttribute is not null && idAttribute is not null)
            {
                context.RegisterSymbolAction(context => AnalyzeNamedType(context, generateSerializerAttribute, idAttribute), SymbolKind.NamedType);
            }
        });
    }

    private static void AnalyzeNamedType(SymbolAnalysisContext context, INamedTypeSymbol generateSerializerAttribute, INamedTypeSymbol idAttribute)
    {
        var typeSymbol = (INamedTypeSymbol)context.Symbol;
        if (!typeSymbol.HasAttribute(generateSerializerAttribute))
        {
            return;
        }

        List<AttributeArgumentBag<uint>> bags = [];
        foreach (var member in typeSymbol.GetMembers())
        {
            foreach (var attribute in member.GetAttributes())
            {
                if (!idAttribute.Equals(attribute.AttributeClass, SymbolEqualityComparer.Default))
                {
                    continue;
                }

                if (attribute.ConstructorArguments.Length == 1 &&
                    attribute.ConstructorArguments[0].Value is uint idValue)
                {
                    var attributeSyntax = (AttributeSyntax)attribute.ApplicationSyntaxReference!.GetSyntax();
                    bags.Add(new AttributeArgumentBag<uint>(idValue, attributeSyntax.GetLocation()));
                }
            }
        }

        ReportDuplicates(context, bags);

        // The serializer writes primary-constructor members in a separate section with its own ID space.
        ReportDuplicates(context, GetPrimaryConstructorIds(typeSymbol));
    }

    /// <summary>
    /// Gets the effective IDs of primary-constructor parameters which the generated serializer writes,
    /// matching the code generator: an [Id] on the parameter, otherwise the parameter's position.
    /// </summary>
    private static List<AttributeArgumentBag<uint>> GetPrimaryConstructorIds(INamedTypeSymbol typeSymbol)
    {
        List<AttributeArgumentBag<uint>> bags = [];
        var constructorParameters = SerializableSchema.ResolveConstructorParameters(
            typeSymbol,
            SerializableSchema.GetIncludePrimaryConstructorParameters(typeSymbol));
        if (constructorParameters.IsEmpty)
        {
            return bags;
        }

        HashSet<IParameterSymbol> parameters = new(SymbolEqualityComparer.Default);
        var members = SerializableSchema.GetMembers(typeSymbol);
        foreach (var property in members.OfType<IPropertySymbol>())
        {
            // A property with its own [Id], or whose backing field has one, is written in the body section.
            if (SerializableSchema.GetId(property) is not null
                || SerializableSchema.GetMatchingField(property, members) is { } field && SerializableSchema.GetId(field) is not null)
            {
                continue;
            }

            if (SerializableSchema.GetMatchingPrimaryConstructorParameter(property, constructorParameters) is { } parameter)
            {
                parameters.Add(parameter);
            }
        }

        foreach (var parameter in constructorParameters)
        {
            if (!parameters.Contains(parameter))
            {
                continue;
            }

            var idAttribute = parameter.GetAttributes()
                .FirstOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() == Constants.IdAttributeFullyQualifiedName);
            var location = idAttribute?.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                ?? parameter.Locations.FirstOrDefault(location => location.IsInSource);
            if (location is not null)
            {
                bags.Add(new AttributeArgumentBag<uint>(
                    SerializableSchema.GetId(parameter) ?? (uint)constructorParameters.IndexOf(parameter),
                    location));
            }
        }

        return bags;
    }

    private static void ReportDuplicates(SymbolAnalysisContext context, List<AttributeArgumentBag<uint>> bags)
    {
        var duplicateIds = bags
           .GroupBy(id => id.Value)
           .Where(group => group.Count() > 1)
           .Select(group => group.Key);

        if (!duplicateIds.Any())
        {
            return;
        }

        foreach (var duplicateId in duplicateIds)
        {
            var filteredBags = bags.Where(x => x.Value == duplicateId);
            var duplicateCount = filteredBags.Count();

            if (duplicateCount > 1)
            {
                foreach (var bag in filteredBags)
                {
                    var builder = ImmutableDictionary.CreateBuilder<string, string?>();

                    builder.Add("IdValue", bag.Value.ToString());

                    context.ReportDiagnostic(Diagnostic.Create(
                       descriptor: Rule,
                       location: bag.Location,
                       properties: builder.ToImmutable()));
                }
            }
        }
    }
}
