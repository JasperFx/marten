using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Core.TypeScanning;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Schema;

public class SubClasses: IEnumerable<SubClassMapping>
{
    private readonly StoreOptions _options;
    private readonly DocumentMapping _parent;
    private readonly IList<SubClassMapping> _subClasses = new List<SubClassMapping>();

    public SubClasses(DocumentMapping parent, StoreOptions options)
    {
        _parent = parent;
        _options = options;
    }

    /// <summary>marten#6519: the same sub classes under another copy of the parent.</summary>
    internal SubClasses For(DocumentMapping parent)
    {
        var copy = new SubClasses(parent, _options);
        foreach (var subClass in _subClasses) copy._subClasses.Add(subClass.For(parent));
        return copy;
    }

    public IEnumerator<SubClassMapping> GetEnumerator()
    {
        return _subClasses.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public void Add(Type subclassType, IEnumerable<MappedType> otherSubclassTypes, string alias)
    {
        VerifyIsSubclass(subclassType);

        var subclass = new SubClassMapping(subclassType, _parent, _options, otherSubclassTypes, alias);
        _subClasses.Add(subclass);
    }

    public void Add(Type subclassType, string? alias = null)
    {
        VerifyIsSubclass(subclassType);

        var subclass = new SubClassMapping(subclassType, _parent, _options, alias);
        _subClasses.Add(subclass);
    }

    private void VerifyIsSubclass(Type subclassType)
    {
        if (!subclassType.CanBeCastTo(_parent.DocumentType))
        {
            throw new ArgumentOutOfRangeException(nameof(subclassType),
                $"Type '{subclassType.FullNameInCode()}' cannot be cast to '{_parent.DocumentType.FullNameInCode()}'");
        }
    }


    /// <summary>
    ///     Programmatically directs Marten to map all the subclasses of <cref name="T" /> to a hierarchy of types.
    ///     <c>Unadvised in projects with many types.</c>
    /// </summary>
    /// <returns></returns>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public void AddHierarchy()
    {
        var baseType = _parent.DocumentType;


        var assembly = baseType.GetTypeInfo().Assembly;

        var types = new AssemblyTypes(assembly);
        var allSubclassTypes = types.ClosedTypes.Concretes
            .Where(x => x.CanBeCastTo(baseType) && x != baseType);

        foreach (var subclassType in allSubclassTypes) Add(subclassType);
    }


    /// <summary>
    ///     Programmatically directs Marten to map all the subclasses of <cref name="T" /> to a hierarchy of types
    /// </summary>
    /// <param name="allSubclassTypes">
    ///     All the subclass types of <cref name="T" /> that you wish to map.
    ///     You can use either params of <see cref="Type" /> or <see cref="MappedType" /> or a mix, since Type can implicitly
    ///     convert to MappedType (without an alias)
    /// </param>
    /// <returns></returns>
    public void AddHierarchy(params MappedType[] allSubclassTypes)
    {
        allSubclassTypes.Each(subclassType =>
            Add(
                subclassType.Type,
                allSubclassTypes.Except(new[] { subclassType }),
                subclassType.Alias
            )
        );
    }
}
