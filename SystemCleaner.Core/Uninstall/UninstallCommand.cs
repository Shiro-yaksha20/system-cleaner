using System;
using System.IO;
using System.Text.RegularExpressions;

namespace SystemCleaner.Core.Uninstall;

internal static class UninstallCommand
{
    /// <summary>The program a registry command starts. The command can also be just a path, such as a shortcut's.</summary>
    public static string FindProgram(string command)
    {
        var expanded = Environment.ExpandEnvironmentVariables(command).Trim();
        return Path.Exists(expanded) ? expanded : Split(expanded).FileName;
    }

    /// <summary>
    /// Splits a registry uninstall string into the program and its arguments. Paths with spaces are often unquoted there.
    /// </summary>
    public static (string FileName, string Arguments) Split(string command)
    {
        command = command.Trim();

        string fileName;
        string arguments;
        var closingQuote = command.StartsWith('"') ? command.IndexOf('"', 1) : -1;
        if (closingQuote > 0)
        {
            fileName = command[1..closingQuote];
            arguments = command[(closingQuote + 1)..];
        }
        else
        {
            var match = Regex.Match(command, @"^(.+?\.(?:exe|com|bat|cmd))(?:\s+(.*))?$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var firstSpace = command.IndexOf(' ');
            (fileName, arguments) = match.Success
                ? (match.Groups[1].Value, match.Groups[2].Value)
                : firstSpace < 0 ? (command, string.Empty) : (command[..firstSpace], command[firstSpace..]);
        }

        arguments = arguments.Trim();
        if (Regex.IsMatch(fileName, @"(^|\\)msiexec(\.exe)?$", RegexOptions.IgnoreCase))
        {
            // Many installers register "/I{code}", which opens repair instead of removing the app.
            arguments = Regex.Replace(arguments, @"/i(?=\s*\{)", "/X", RegexOptions.IgnoreCase);
        }

        return (fileName, arguments);
    }
}
