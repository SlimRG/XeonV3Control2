namespace XeonV3Control.Tests;

[TestClass]
public sealed class LgaSocketReferenceTests
{
    [TestMethod]
    public void ReferenceMatchesSocketOrientationAndContainsOnlyDocumentedContactGroups()
    {
        string path = RepositoryTestFiles.Find("src", "XeonV3Control.App", "Assets", "Lga2011-3.socket.tsv");
        string[][] contacts = File.ReadLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#'))
            .Select(line => line.Split('\t'))
            .ToArray();

        Assert.HasCount(2011, contacts);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var positions = new HashSet<(int X, int Y)>();
        foreach (string[] contact in contacts)
        {
            Assert.HasCount(5, contact);
            int x = int.Parse(contact[0], System.Globalization.CultureInfo.InvariantCulture);
            int y = int.Parse(contact[1], System.Globalization.CultureInfo.InvariantCulture);
            Assert.IsTrue(x is >= 0 and < 86 && y is >= 0 and < 58 && x % 2 != y % 2);
            Assert.IsTrue(names.Add(contact[2]));
            Assert.IsTrue(positions.Add((x, y)));

            string signal = contact[3];
            Assert.IsTrue(contact[4] switch
            {
                "Ground" => signal == "VSS",
                "Power" => signal.StartsWith("VCC", StringComparison.Ordinal),
                "Interface" => new[] { "DDR", "PE1", "PE2", "PE3", "QPI", "DMI" }.Any(prefix =>
                    signal.StartsWith(prefix, StringComparison.Ordinal)),
                "Other" => !signal.StartsWith("VCC", StringComparison.Ordinal) &&
                    signal != "VSS" && signal.Length > 0,
                _ => false
            });
        }
        CollectionAssert.AreEqual(new[] { "4", "3", "E55", "PE1A_RX_DN[3]", "Interface" },
            contacts.Single(contact => contact[2] == "E55"));
        CollectionAssert.AreEqual(new[] { "5", "0", "F58", "RSVD", "Other" }, contacts[0]);
        CollectionAssert.AreEqual(new[] { "25", "0", "AF58", "PE2B_RX_DP[7]", "Interface" },
            contacts.Single(contact => contact[2] == "AF58"));
        CollectionAssert.AreEqual(new[] { "27", "6", "AH52", "TXT_AGENT", "Other" },
            contacts.Single(contact => contact[2] == "AH52"));
        Assert.AreEqual(14, contacts.Count(contact => contact[1] == "6" && int.Parse(contact[0]) <= 27));
        Assert.IsFalse(positions.Contains((42, 29)), "The empty center must not contain a contact.");
    }
}
