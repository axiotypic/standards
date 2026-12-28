namespace Standards.Tests;

public sealed class MemorySafetyTests
{
    [Fact]
    public void Cli_is_compiled_under_the_updated_memory_safety_rules()
    {
        Assert.Contains(typeof(Cli).Module.CustomAttributes, static attribute =>
            attribute.AttributeType.FullName == "System.Runtime.CompilerServices.MemorySafetyRulesAttribute");
    }
}
