using System;

namespace LinqTests.Bugs;

// Bug_854's facts moved to the shared SoftDeleteCompliance and DocumentConjoinedTenancyCompliance OR-predicate
// facts (jasperfx#1471); the document type stays for LinqTests.SoftDeletes.
public class SoftDeletedItem
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public string Name { get; set; }
}
