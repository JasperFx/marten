using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Marten;
using Marten.Linq;
using Marten.Newtonsoft;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;

namespace LinqTests.Bugs;

public class RepaintedDoc
{
    // Each serializer reads its own attribute
    public enum Paint
    {
        None,

        [JsonStringEnumMemberName("dark-red")]
        [EnumMember(Value = "dark-red")]
        Red,

        [JsonStringEnumMemberName("blue+green")]
        [EnumMember(Value = "blue+green")]
        Teal,

        Black
    }

    public Guid Id { get; set; }
    public Paint Color { get; set; }
    public Paint Copied { get; set; }
    public Paint? Maybe { get; set; }
    public List<Paint> Colors { get; set; } = new();
    public List<RepaintedDoc> Children { get; set; } = new();
}

/// <summary>
///     A compiled query bound an enum member by its declared name. With enums stored as strings, a member the serializer
///     stores under another name was never found, without an error (#5376 for compiled queries).
/// </summary>
public class compiled_query_renamed_enum_members: OneOffConfigurationsContext
{
    private static readonly RepaintedDoc.Paint[] _paints = Enum.GetValues<RepaintedDoc.Paint>();

    public abstract class ByColor: ICompiledListQuery<RepaintedDoc>
    {
        public RepaintedDoc.Paint Color { get; set; }

        public abstract Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs();
    }

    public class WithColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Color == Color);
    }

    public class WithoutColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Color != Color);
    }

    public class WithCopiedColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Copied == Color);
    }

    public class WithoutCopiedColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Copied != Color);
    }

    public class WithCopiedColorOrBlack: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Copied.IsOneOf(new[] { Color, RepaintedDoc.Paint.Black }));
    }

    public class WithOptionalColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Maybe == Color);
    }

    public class WithColorOrBlack: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Color.IsOneOf(new[] { Color, RepaintedDoc.Paint.Black }));
    }

    public class WithColorInList: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Colors.Contains(Color));
    }

    public class WithChildOfColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Children.Any(c => c.Color == Color));
    }

    public class WithChildWithoutColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Children.Any(c => c.Color != Color));
    }

    public class WithAnyColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Colors.Any(c => c == Color));
    }

    public class WithAnyOtherColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Colors.Any(c => c != Color));
    }

    public class WithChildWithColorInList: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Children.Any(c => c.Colors.Contains(Color)));
    }

    public class WithOneChildOfColor: ByColor
    {
        public override Expression<Func<IMartenQueryable<RepaintedDoc>, IEnumerable<RepaintedDoc>>> QueryIs() =>
            q => q.Where(x => x.Children.Count(c => c.Color == Color) == 1);
    }

    public class VarnishedDoc
    {
        public enum Varnish: byte { Matt, Gloss }

        public Guid Id { get; set; }
        public Varnish Coat { get; set; }
    }

    public class WithCoat: ICompiledListQuery<VarnishedDoc>
    {
        public VarnishedDoc.Varnish Coat { get; set; }

        public Expression<Func<IMartenQueryable<VarnishedDoc>, IEnumerable<VarnishedDoc>>> QueryIs() =>
            q => q.Where(x => x.Coat == Coat);
    }

    [Theory]
    [InlineData(EnumStorage.AsInteger, EnumStorage.AsInteger)]
    [InlineData(EnumStorage.AsInteger, EnumStorage.AsString)]
    [InlineData(EnumStorage.AsString, EnumStorage.AsInteger)]
    [InlineData(EnumStorage.AsString, EnumStorage.AsString)]
    public async Task the_enum_of_a_duplicated_field_can_be_a_byte(EnumStorage enumStorage, EnumStorage duplicatedAs)
    {
        StoreOptions(opts =>
        {
            opts.UseSystemTextJsonForSerialization(enumStorage);
            opts.Advanced.DuplicatedFieldEnumStorage = duplicatedAs;
            opts.Schema.For<VarnishedDoc>().Duplicate(x => x.Coat);
        });

        var gloss = new VarnishedDoc { Coat = VarnishedDoc.Varnish.Gloss };
        theSession.Store(gloss, new VarnishedDoc { Coat = VarnishedDoc.Varnish.Matt });
        await theSession.SaveChangesAsync();

        var coats = new[] { VarnishedDoc.Varnish.Gloss };
        (await theSession.Query<VarnishedDoc>().SingleAsync(x => x.Coat == VarnishedDoc.Varnish.Gloss)).Id.ShouldBe(gloss.Id);
        (await theSession.Query<VarnishedDoc>().SingleAsync(x => x.Coat.IsOneOf(coats))).Id.ShouldBe(gloss.Id);
        (await theSession.Query<VarnishedDoc>().SingleAsync(x => coats.Contains(x.Coat))).Id.ShouldBe(gloss.Id);
        (await theSession.QueryAsync(new WithCoat { Coat = VarnishedDoc.Varnish.Gloss })).Single().Id.ShouldBe(gloss.Id);
    }

    [Theory]
    [InlineData(true, EnumStorage.AsInteger, EnumStorage.AsInteger)]
    [InlineData(true, EnumStorage.AsString, EnumStorage.AsString)]
    [InlineData(true, EnumStorage.AsString, EnumStorage.AsInteger)]
    [InlineData(true, EnumStorage.AsInteger, EnumStorage.AsString)]
    [InlineData(false, EnumStorage.AsInteger, EnumStorage.AsInteger)]
    [InlineData(false, EnumStorage.AsString, EnumStorage.AsString)]
    [InlineData(false, EnumStorage.AsString, EnumStorage.AsInteger)]
    [InlineData(false, EnumStorage.AsInteger, EnumStorage.AsString)]
    public async Task finds_every_color(bool systemTextJson, EnumStorage enumStorage, EnumStorage duplicatedAs)
    {
        StoreOptions(opts =>
        {
            if (systemTextJson)
            {
                opts.UseSystemTextJsonForSerialization(enumStorage);
            }
            else
            {
                opts.UseNewtonsoftForSerialization(enumStorage);
            }

            opts.Advanced.DuplicatedFieldEnumStorage = duplicatedAs;
            opts.Schema.For<RepaintedDoc>().Duplicate(x => x.Copied);
        });

        theSession.Store(_paints.Select(paint => new RepaintedDoc
        {
            Color = paint, Copied = paint, Maybe = paint, Colors = [paint], Children = [new() { Color = paint, Colors = [paint] }]
        }).ToArray());
        await theSession.SaveChangesAsync();

        var wrong = new List<string>();
        foreach (var paint in _paints)
        {
            var others = _paints.Where(x => x != paint).ToArray();
            foreach (var (query, expected) in new (ByColor, RepaintedDoc.Paint[])[]
                     {
                         (new WithColor(), [paint]),
                         (new WithoutColor(), others),
                         (new WithCopiedColor(), [paint]),
                         (new WithoutCopiedColor(), others),
                         (new WithCopiedColorOrBlack(), [paint, RepaintedDoc.Paint.Black]),
                         (new WithOptionalColor(), [paint]),
                         (new WithColorOrBlack(), [paint, RepaintedDoc.Paint.Black]),
                         (new WithColorInList(), [paint]),
                         (new WithChildOfColor(), [paint]),
                         (new WithChildWithoutColor(), others),
                         (new WithAnyColor(), [paint]),
                         (new WithAnyOtherColor(), others),
                         (new WithChildWithColorInList(), [paint]),
                         (new WithOneChildOfColor(), [paint])
                     })
            {
                query.Color = paint;
                string found;
                try
                {
                    found = string.Join(",", (await theSession.QueryAsync(query)).Select(x => x.Color).Order());
                }
                catch (Exception e)
                {
                    found = e.Message;
                }

                if (found != string.Join(",", expected.Distinct().Order()))
                {
                    wrong.Add($"{query.GetType().Name} {paint}: {found}");
                }
            }

            // The column of a duplicated field has a form of its own in an ordinary query too
            var paints = new[] { paint };
            var set = paints.ToHashSet();
            foreach (var filter in new Expression<Func<RepaintedDoc, bool>>[]
                     {
                         x => x.Copied == paint,
                         x => x.Copied.IsOneOf(paint),
                         x => !x.Copied.IsOneOf(others),
                         x => paints.Contains(x.Copied),
                         x => set.Contains(x.Copied),
                         x => !(x.Copied != paint)
                     })
            {
                var colors = await theSession.Query<RepaintedDoc>().Where(filter).Select(x => x.Color).ToListAsync();
                if (!colors.SequenceEqual(paints))
                {
                    wrong.Add($"{filter} {paint}: {string.Join(",", colors)}");
                }
            }
        }

        wrong.ShouldBeEmpty();
    }
}
