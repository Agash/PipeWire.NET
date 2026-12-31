#!/usr/bin/env dotnet
// Merges the Cobertura reports of several machines into one and writes a summary of it.
//
//   dotnet run eng/MergeCoverage.cs -- <folder with *.cobertura.xml> <merged file> [summary file]
//
// The summary is Markdown, added to the end of its file, or written to the console without one.

#:property PublishAot=false
#:property GenerateDocumentationFile=false

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

if (args.Length is not (2 or 3))
{
    Console.Error.WriteLine("Name the folder with the reports and the file to write.");
    return 2;
}

string work = Directory.CreateTempSubdirectory("coverage-").FullName;
try
{
    List<string> reports = [];
    foreach (
        string report in Directory.EnumerateFiles(
            args[0],
            "*.cobertura.xml",
            SearchOption.AllDirectories
        )
    )
    {
        // A report names the sources by where they were on its machine, and the merge matches files by name.
        var document = XDocument.Load(report);
        foreach (XAttribute file in document.Descendants().Attributes("filename"))
        {
            file.Value = Regex.Replace(
                file.Value.Replace('\\', '/'),
                "^.*?/(?=(?:src|tests|samples)/)",
                ""
            );
        }

        foreach (XElement source in document.Descendants("source"))
        {
            source.Value = ".";
        }

        string normalized = Path.Combine(work, $"{reports.Count}.cobertura.xml");
        document.Save(normalized);
        reports.Add(normalized);
    }

    if (reports.Count == 0)
    {
        Console.Error.WriteLine($"There are no reports in {args[0]}.");
        return 1;
    }

    using Process merge = Process.Start(
        "dnx",
        [
            "dotnet-coverage@18.11.2",
            "--yes",
            "--",
            "merge",
            "--output",
            args[1],
            "--output-format",
            "cobertura",
            .. reports,
        ]
    );
    await merge.WaitForExitAsync();
    if (merge.ExitCode != 0)
    {
        return merge.ExitCode;
    }
}
finally
{
    Directory.Delete(work, recursive: true);
}

XElement total = XDocument.Load(args[1]).Root!;
string[] summary =
[
    "### Coverage, every leg merged",
    "",
    "| Metric | Covered | Total | Rate |",
    "| --- | ---: | ---: | ---: |",
    $"| Lines | {total.Attribute("lines-covered")!.Value} | {total.Attribute("lines-valid")!.Value} | {Rate(total, "line-rate")} |",
    $"| Branches | {total.Attribute("branches-covered")!.Value} | {total.Attribute("branches-valid")!.Value} | {Rate(total, "branch-rate")} |",
    "",
    "| Assembly | Lines | Branches |",
    "| --- | ---: | ---: |",
    .. total
        .Descendants("package")
        .OrderBy(static package => package.Attribute("name")!.Value, StringComparer.Ordinal)
        .Select(static package =>
            $"| {package.Attribute("name")!.Value} | {Rate(package, "line-rate")} | {Rate(package, "branch-rate")} |"
        ),
];
if (args.Length == 3)
{
    await File.AppendAllLinesAsync(args[2], summary);
}
else
{
    Console.WriteLine(string.Join(Environment.NewLine, summary));
}

return 0;

static string Rate(XElement element, string name) =>
    double.Parse(element.Attribute(name)!.Value, CultureInfo.InvariantCulture)
        .ToString("P1", CultureInfo.InvariantCulture);
