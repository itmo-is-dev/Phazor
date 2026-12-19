using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Phazor.Reactive.Generators.Extensions;
using Phazor.Reactive.Generators.Models.Effects;
using Phazor.Reactive.Generators.Models.Effects.PropertyEffects;
using Phazor.Reactive.Generators.Models.Entities;
using Phazor.Reactive.Generators.Models.Entities.Properties;
using Phazor.Reactive.Generators.Models.Events;
using System.Diagnostics.CodeAnalysis;

namespace Phazor.Reactive.Generators.Receivers;

public class ReactiveEntitySyntaxReceiver
{
    private readonly List<ReactiveEntity> _entities = [];
    private readonly List<ReactiveEvent> _events = [];

    public IReadOnlyCollection<ReactiveEntity> Entities => _entities;
    public IReadOnlyCollection<ReactiveEvent> Events => _events;

    public void OnVisitSyntaxNode(TypeDeclarationSyntax declaration, SemanticModel semanticModel)
    {
        if (declaration is InterfaceDeclarationSyntax interfaceSyntax)
        {
            HandleInterfaceDeclaration(interfaceSyntax, semanticModel);
        }
        else
        {
            HandleTypeDeclaration(declaration, semanticModel);
        }
    }

    private void HandleInterfaceDeclaration(InterfaceDeclarationSyntax interfaceSyntax, SemanticModel semanticModel)
    {
        INamedTypeSymbol? reactiveEntityUntypedInterface = semanticModel.Compilation
            .GetTypeByMetadataName(Constants.ReactiveEntityMetadataName);

        ISymbol? interfaceUntyped = semanticModel.GetDeclaredSymbol(interfaceSyntax);

        if (reactiveEntityUntypedInterface is null || interfaceUntyped is not INamedTypeSymbol interfaceSymbol)
            return;

        INamedTypeSymbol? reactiveEntityInterface = interfaceSymbol.AllInterfaces
            .SingleOrDefault(x => x.ConstructedFrom.EqualsDefault(reactiveEntityUntypedInterface));

        if (reactiveEntityInterface?.TypeArguments is not [INamedTypeSymbol identifierType])
            return;

        IEnumerable<IPropertySymbol> observableProperties = interfaceSymbol
            .GetMembers()
            .OfType<IPropertySymbol>();

        IReactiveProperty[] reactiveProperties = ParseProperties(observableProperties, semanticModel).ToArray();

        _entities.Add(new ReactiveEntity(interfaceSymbol, identifierType, reactiveProperties));
    }

    private void HandleTypeDeclaration(TypeDeclarationSyntax typeSyntax, SemanticModel semanticModel)
    {
        INamedTypeSymbol? genericReactiveEventInterface = semanticModel.Compilation
            .GetTypeByMetadataName(Constants.ReactiveEventMetadataName);

        ISymbol? typeUntyped = semanticModel.GetDeclaredSymbol(typeSyntax);

        if (genericReactiveEventInterface is null || typeUntyped is not INamedTypeSymbol eventTypeSymbol)
            return;

        INamedTypeSymbol reactiveEventInterface = genericReactiveEventInterface.Construct(eventTypeSymbol);

        if (eventTypeSymbol.AllInterfaces.Contains(reactiveEventInterface) is false)
            return;

        IMethodSymbol? handleMethodSymbol = eventTypeSymbol
            .GetMembers()
            .OfType<IMethodSymbol>()
            .SingleOrDefault(x => x.Name.Equals("Handle", StringComparison.OrdinalIgnoreCase));

        if (handleMethodSymbol is null)
            return;

        SyntaxNode handleMethodSyntax = handleMethodSymbol.DeclaringSyntaxReferences.Single().GetSyntax();
        IOperation? handleMethodOperation = semanticModel.GetOperation(handleMethodSyntax);

        if (handleMethodOperation is not IMethodBodyOperation handleMethodBodyOperation)
            return;

        INamedTypeSymbol? handlerBuilderSymbol = semanticModel.Compilation
            .GetTypeByMetadataName(Constants.HandlerBuilderMetadataName);

        if (handlerBuilderSymbol is null)
            return;

        IEnumerable<IInvocationOperation> effectRoots = EntityEffect.FilterEffectRoots(
            operations: handleMethodBodyOperation.Descendants(),
            semanticModel.Compilation);

        EntityEffect[] effects = GetEffectFromRoots(effectRoots, semanticModel).ToArray();
        _events.Add(new ReactiveEvent(eventTypeSymbol, effects));
    }

    private IEnumerable<EntityEffect> GetEffectFromRoots(
        IEnumerable<IInvocationOperation> roots,
        SemanticModel semanticModel)
    {
        foreach (IInvocationOperation root in roots)
        {
            if (TryGetEffectFromRoot(root, semanticModel, out EntityEffect? effect))
                yield return effect;
        }
    }

    private bool TryGetEffectFromRoot(
        IInvocationOperation effectRoot,
        SemanticModel semanticModel,
        [NotNullWhen(true)] out EntityEffect? effect)
    {
        effect = null;

        if (EntityEffect.TryGetEntityType(effectRoot, out INamedTypeSymbol? entityType) is false)
            return false;

        if (effectRoot.Parent is not IInvocationOperation idSelectorOperation)
            return false;

        if (EntityEffect.TryGetIdentifierSelectorLambda(idSelectorOperation,
                out SimpleLambdaExpressionSyntax? idSelectorLambda) is false)
        {
            return false;
        }

        if (idSelectorOperation.Parent is not IInvocationOperation propertySelectorOperation)
            return false;

        if (EntityEffect.TryGetProperty(propertySelectorOperation,
                out IPropertyReferenceOperation? propertyReferenceOperation) is false)
        {
            return false;
        }

        INamedTypeSymbol? enumerableGenericSymbol = semanticModel.Compilation
            .GetTypeByMetadataName(Constants.EnumerableMetadataName);

        INamedTypeSymbol? observableGenericSymbol = semanticModel.Compilation
            .GetTypeByMetadataName(Constants.ObservableMetadataName);

        if (enumerableGenericSymbol is null || observableGenericSymbol is null)
            return false;

        if (propertyReferenceOperation.Property.Type is not INamedTypeSymbol propertyType)
            return false;

        IEntityPropertyEffect? propertyEffect;

        if (propertyType.ConstructedFrom.EqualsDefault(observableGenericSymbol))
        {
            if (propertyType.TypeArguments is not [INamedTypeSymbol propertyValueType])
                return false;

            if (propertyValueType.ConstructedFrom.EqualsDefault(enumerableGenericSymbol))
            {
                TryParseCollectionPropertyEffect(
                    semanticModel.Compilation,
                    propertySelectorOperation,
                    propertyReferenceOperation,
                    out propertyEffect);
            }
            else
            {
                TryParsePropertyEffect(propertySelectorOperation, propertyReferenceOperation, out propertyEffect);
            }
        }
        else
        {
            TryParseValuePropertyEffect(propertySelectorOperation, propertyReferenceOperation, out propertyEffect);
        }

        if (propertyEffect is null)
            return false;

        effect = new EntityEffect(
            entityType,
            idSelectorLambda,
            propertyEffect);

        return true;
    }

    private void TryParsePropertyEffect(
        IInvocationOperation propertySelectorOperation,
        IPropertyReferenceOperation propertyReferenceOperation,
        [NotNullWhen(true)] out IEntityPropertyEffect? effect)
    {
        effect = null;

        if (propertySelectorOperation.Parent is not IInvocationOperation changeToOperation)
            return;

        if (changeToOperation.Arguments is not
            [{ Syntax: ArgumentSyntax { Expression: SimpleLambdaExpressionSyntax valueLambda } }])
        {
            return;
        }

        effect = new PropertyEffect(propertyReferenceOperation.Property, valueLambda);
    }

    private void TryParseCollectionPropertyEffect(
        Compilation compilation,
        IInvocationOperation propertySelectorOperation,
        IPropertyReferenceOperation propertyReferenceOperation,
        [NotNullWhen(true)] out IEntityPropertyEffect? effect)
    {
        effect = null;

        if (propertySelectorOperation.Parent is not IInvocationOperation actionOperation)
            return;

        if (CollectionPropertyEffect.TryGetEffectAction(actionOperation,
                compilation,
                out Models.Effects.CollectionEffectActions.ICollectionEffectAction? action) is false)
        {
            return;
        }

        effect = new CollectionPropertyEffect(
            propertyReferenceOperation.Property,
            action);
    }

    private void TryParseValuePropertyEffect(
        IInvocationOperation propertySelectorOperation,
        IPropertyReferenceOperation propertyReferenceOperation,
        [NotNullWhen(true)] out IEntityPropertyEffect? effect)
    {
        effect = null;

        if (propertySelectorOperation.Parent is not IInvocationOperation changeToOperation)
            return;

        if (changeToOperation.Arguments is not
            [{ Syntax: ArgumentSyntax { Expression: SimpleLambdaExpressionSyntax valueLambda } }])
        {
            return;
        }

        effect = new ValuePropertyEffect(propertyReferenceOperation.Property, valueLambda);
    }

    private IEnumerable<IReactiveProperty> ParseProperties(
        IEnumerable<IPropertySymbol> properties,
        SemanticModel semanticModel)
    {
        INamedTypeSymbol? observableGenericInterface = semanticModel.Compilation
            .GetTypeByMetadataName(Constants.ObservableMetadataName);

        INamedTypeSymbol? enumerableGenericInterface = semanticModel.Compilation
            .GetTypeByMetadataName(Constants.EnumerableMetadataName);

        INamedTypeSymbol? ignoreAttribute = semanticModel.Compilation
            .GetTypeByMetadataName(Constants.PhazorIgnoreAttributeMetadataName);

        if (observableGenericInterface is null || enumerableGenericInterface is null || ignoreAttribute is null)
        {
            yield break;
        }

        foreach (IPropertySymbol property in properties)
        {
            if (property.Type is not INamedTypeSymbol propertyType)
                continue;

            bool hasIgnoreAttribute = property
                .GetAttributes()
                .Any(attr => attr.AttributeClass?.EqualsDefault(ignoreAttribute) is true);

            if (hasIgnoreAttribute)
                continue;

            if (propertyType.ConstructedFrom.EqualsDefault(observableGenericInterface) is false)
            {
                yield return new ReactiveValueProperty(property, propertyType);
                continue;
            }

            ITypeSymbol typeSymbolUntyped = propertyType.TypeArguments.Single();

            if (typeSymbolUntyped is not INamedTypeSymbol typeSymbol)
                continue;

            if (typeSymbol.ConstructedFrom.EqualsDefault(enumerableGenericInterface))
            {
                if (typeSymbol.TypeArguments.Single() is not INamedTypeSymbol elementSymbol)
                    continue;

                yield return new ReactiveCollectionProperty(property, elementSymbol);
            }
            else
            {
                yield return new ReactiveProperty(property, typeSymbol);
            }
        }
    }
}
