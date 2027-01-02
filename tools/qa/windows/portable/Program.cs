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

if (args is ["--verify-update", var keys, var manifest, var signature, var wanted, var running])
{
    // For tools/windows-update-signing-check.py: what the release job writes, checked by the app's own code.
    byte[] raw = File.ReadAllBytes(manifest);
    if (!UpdateKeys.Parse(File.ReadAllBytes(keys)).Verify(raw, File.ReadAllBytes(signature))) return 1;
    UpdateManifest.Parse(raw, wanted, running);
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
    HelperServiceTests.Run(Assert);
    UpdateTests.Run(Assert);
    DesktopTests.Run(Assert);
    SdrTests.Run(Assert);
    ObjectEvidenceTests.Run(Assert);
    SurroundTests.Run(Assert);
    Console.WriteLine($"Portable Windows checks passed ({passed} assertions)");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e);
    return 1;
}
