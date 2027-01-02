using AuraTV;

if (args is ["--serve"])
{
    // For tools/ui-qa/t-windows-pairing.js: the real helper, its address and token on stdout, until stdin closes.
    using var helper = new HelperServer(() => [System.Net.IPAddress.Parse("127.0.0.2")], null);
    helper.Start();
    Console.WriteLine($"{helper.BoundPort} {helper.Token}");
    Console.In.ReadToEnd();
    return 0;
}

int passed = 0;
void Assert(bool ok, string label)
{
    if (!ok) throw new Exception("FAIL: " + label);
    passed++;
}

try
{
    HelperTests.Run(Assert);
    Console.WriteLine($"Portable Windows checks passed ({passed} assertions)");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e);
    return 1;
}
