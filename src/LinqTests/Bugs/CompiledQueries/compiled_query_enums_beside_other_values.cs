using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Marten;
using Marten.Linq;
using Marten.Newtonsoft;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Core;

namespace LinqTests.Bugs;

public class ParcelDoc
{
    public enum Paint { None, Red, Blue }

    public enum Size { Small, Large }

    public enum Grade: byte { Low, High }

    public Guid Id { get; set; }
    public Paint Color { get; set; }
    public Paint Copied { get; set; }
    public Size Width { get; set; }
    public Size Height { get; set; }
    public Grade Quality { get; set; }
    public int Number { get; set; }
    public List<Paint> Colors { get; set; } = new();

    public override string ToString() => $"{Color}/{Width}/{Height}/{Quality}/{Number}";
}

/// <summary>
///     The plan of a compiled query finds the parameter of a member by its value. An enum member was planned with the
///     first value of its type, so a literal or the member of another enum with the same number was bound to it.
/// </summary>
public class compiled_query_enums_beside_other_values: OneOffConfigurationsContext
{
    public abstract class ParcelQuery: ICompiledListQuery<ParcelDoc>
    {
        public ParcelDoc.Paint Color { get; set; }

        public abstract Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs();
    }

    public class BesideAnotherEnum: ParcelQuery
    {
        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Color == Color && x.Width == ParcelDoc.Size.Small);
    }

    public class BesideANumber: ParcelQuery
    {
        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Color == Color && x.Number == 0);
    }

    public class BesideItsFirstValue: ParcelQuery
    {
        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Color == Color || x.Color == ParcelDoc.Paint.None);
    }

    public class DuplicatedBesideItsFirstValue: ParcelQuery
    {
        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Copied == Color || x.Copied == ParcelDoc.Paint.None);
    }

    public class InAListWithItsFirstValue: ParcelQuery
    {
        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Color.IsOneOf(new[] { Color, ParcelDoc.Paint.None }));
    }

    public class InAChildListBesideItsFirstValue: ParcelQuery
    {
        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Colors.Contains(Color) || x.Colors.Contains(ParcelDoc.Paint.None));
    }

    public class TwoEnums: ParcelQuery
    {
        public ParcelDoc.Size Width { get; set; }

        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Color == Color && x.Width == Width);
    }

    public class MoreMembersThanValues: ParcelQuery
    {
        public ParcelDoc.Size Width { get; set; }
        public ParcelDoc.Size Height { get; set; }
        public ParcelDoc.Size Either { get; set; }

        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Width == Width && x.Height == Height && (x.Width == Either || x.Color == Color));
    }

    public class ByteBesideAnotherEnum: ParcelQuery
    {
        public ParcelDoc.Grade Quality { get; set; }

        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Color == Color && x.Quality == Quality && x.Width == ParcelDoc.Size.Small);
    }

    [Theory]
    [InlineData(true, EnumStorage.AsInteger)]
    [InlineData(true, EnumStorage.AsString)]
    [InlineData(false, EnumStorage.AsInteger)]
    [InlineData(false, EnumStorage.AsString)]
    public async Task finds_what_linq_to_objects_finds(bool systemTextJson, EnumStorage enumStorage)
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

            opts.Schema.For<ParcelDoc>().Duplicate(x => x.Copied);
        });

        await assertFindsWhatLinqToObjectsFinds((color, size, grade) =>
        [
            new BesideAnotherEnum { Color = color },
            new BesideANumber { Color = color },
            new BesideItsFirstValue { Color = color },
            new DuplicatedBesideItsFirstValue { Color = color },
            new InAListWithItsFirstValue { Color = color },
            new InAChildListBesideItsFirstValue { Color = color },
            new TwoEnums { Color = color, Width = size },
            new MoreMembersThanValues { Color = color, Width = size, Height = ParcelDoc.Size.Large },
            new ByteBesideAnotherEnum { Color = color, Quality = grade }
        ]);
    }

    public class WithComputedNumber: ParcelQuery
    {
        public int Number => Color switch
        {
            ParcelDoc.Paint.None => 7,
            ParcelDoc.Paint.Red => 0,
            ParcelDoc.Paint.Blue => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(Color))
        };

        // Equal to the number of Red, so the plan can't be made from the values of the caller either
        public int Other { get; set; }

        public override Expression<Func<IMartenQueryable<ParcelDoc>, IEnumerable<ParcelDoc>>> QueryIs() =>
            q => q.Where(x => x.Number == Number && x.Number >= Other && x.Color == Color);
    }

    [Fact]
    public async Task a_query_can_refuse_a_number_that_is_no_value_of_its_enum()
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization(EnumStorage.AsString));

        await assertFindsWhatLinqToObjectsFinds((_, _, _) =>
            [new WithComputedNumber { Color = ParcelDoc.Paint.Red }, new WithComputedNumber { Color = ParcelDoc.Paint.Blue }]);
    }

    [Fact]
    public async Task a_converter_can_refuse_the_number_of_an_enum()
    {
        StoreOptions(opts => opts.UseSystemTextJsonForSerialization(EnumStorage.AsString,
            configure: json => json.Converters.Insert(0, new JsonStringEnumConverter(allowIntegerValues: false))));

        await assertFindsWhatLinqToObjectsFinds((color, size, _) =>
        [
            new BesideAnotherEnum { Color = color },
            new BesideANumber { Color = color },
            new TwoEnums { Color = color, Width = size }
        ]);
    }

    private async Task assertFindsWhatLinqToObjectsFinds(
        Func<ParcelDoc.Paint, ParcelDoc.Size, ParcelDoc.Grade, ParcelQuery[]> queries)
    {
        var parcels =
            (from color in Enum.GetValues<ParcelDoc.Paint>()
                from width in Enum.GetValues<ParcelDoc.Size>()
                from height in Enum.GetValues<ParcelDoc.Size>()
                from grade in Enum.GetValues<ParcelDoc.Grade>()
                from number in new[] { 0, 1 }
                select new ParcelDoc
                {
                    Color = color,
                    Copied = color,
                    Colors = [color],
                    Width = width,
                    Height = height,
                    Quality = grade,
                    Number = number
                }).ToArray();

        theSession.Store(parcels);
        await theSession.SaveChangesAsync();

        var wrong = new List<string>();
        foreach (var query in from color in Enum.GetValues<ParcelDoc.Paint>()
                 from size in Enum.GetValues<ParcelDoc.Size>()
                 from grade in Enum.GetValues<ParcelDoc.Grade>()
                 from query in queries(color, size, grade)
                 select query)
        {
            var where = (MethodCallExpression)query.QueryIs().Body;
            var filter = (Expression<Func<ParcelDoc, bool>>)((UnaryExpression)where.Arguments[1]).Operand;
            var expected = parcels.Where(filter.Compile()).Select(x => x.ToString()).Order().ToArray();

            string[] found;
            try
            {
                found = (await theSession.QueryAsync(query)).Select(x => x.ToString()).Order().ToArray();
            }
            catch (Exception e)
            {
                found = [e.Message];
            }

            if (!found.SequenceEqual(expected))
            {
                wrong.Add($"{query.GetType().Name} {query.Color}: {found.Length} of {expected.Length}, {found.FirstOrDefault()}");
            }
        }

        wrong.Distinct().ShouldBeEmpty();
    }
}
