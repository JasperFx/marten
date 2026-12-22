using System;
using System.Linq;
using System.Threading.Tasks;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Marten;

namespace LinqTests.Bugs;

public class SoftDeletedItem
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public string Name { get; set; }
}

public partial class tenancy_and_soft_delete_regressions: OneOffConfigurationsContext
{
}
