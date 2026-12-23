using Kaimo_File_Server.Web.DynamicHelpers;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Helpers;

public class ContextMenuConfigTests
{
    // The editor always stores an order; without one here, the first save would look like a reordering.
    [Fact]
    public void Default_NamesItsOrder()
        => Assert.Equal(ContextMenuConfig.DefaultOrder, ContextMenuConfig.Default().Order);
}
