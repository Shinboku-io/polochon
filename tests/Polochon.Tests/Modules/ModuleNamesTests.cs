using Polochon.Abstractions.Modules;
using Xunit;

namespace Polochon.Tests.Modules
{
    /// <summary>Tests for <see cref="ModuleNames"/>: the kebab-case and snake_case names derived from a module's name.</summary>
    public sealed class ModuleNamesTests
    {
        /// <summary>Words are split on case changes, acronyms and separators, then lowercased.</summary>
        /// <param name="moduleName">The module's name.</param>
        /// <param name="kebab">The expected kebab-case name.</param>
        /// <param name="snake">The expected snake_case name.</param>
        [Theory(DisplayName = "A module name is split into lowercase words")]
        [InlineData("Orders", "orders", "orders")]
        [InlineData("OrderHistory", "order-history", "order_history")]
        [InlineData("orderHistory", "order-history", "order_history")]
        [InlineData("IOTDevices", "iot-devices", "iot_devices")]
        [InlineData("SchoolIOT", "school-iot", "school_iot")]
        [InlineData("Orders2Archive", "orders2-archive", "orders2_archive")]
        [InlineData("order history", "order-history", "order_history")]
        [InlineData("Order.History", "order-history", "order_history")]
        [InlineData("fake-azure-queue", "fake-azure-queue", "fake_azure_queue")]
        [InlineData("order__history", "order-history", "order_history")]
        [InlineData("-Orders-", "orders", "orders")]
        public void SplitsIntoLowercaseWords(string moduleName, string kebab, string snake)
        {
            Assert.Equal(kebab, ModuleNames.ToKebabCase(moduleName));
            Assert.Equal(snake, ModuleNames.ToSnakeCase(moduleName));
        }

        /// <summary>A name with nothing to derive from is refused.</summary>
        /// <param name="moduleName">The module's name.</param>
        [Theory(DisplayName = "A module name without ASCII letters or digits is refused")]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("--")]
        [InlineData("é")]
        public void RefusesNamesWithoutLettersOrDigits(string moduleName)
        {
            _ = Assert.ThrowsAny<ArgumentException>(() => ModuleNames.ToKebabCase(moduleName));
            _ = Assert.ThrowsAny<ArgumentException>(() => ModuleNames.ToSnakeCase(moduleName));
        }
    }
}
