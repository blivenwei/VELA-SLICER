using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using SlicerNet.Core.Validation;
using SlicerNet.Core.Validation.Collision;

namespace SlicerNet.Cli;

/// <summary><c>collide</c> 子命令：对已有 G-code 做机头碰撞检查，写 <c>tco_collision.json</c>。只读。退出码：0 无碰撞、1 有碰撞、2 用法或输入错误。</summary>
internal static class CollideCommand
{
    public static readonly IReadOnlyList<OptionSpec> Specs = [new("--out", true)];

    public static int Run(ParsedArgs args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        if (args.Positionals.Count != 1)
        {
            stderr.WriteLine("collide expects exactly one G-code file.");
            return ExitCode.Usage;
        }

        string input = args.Positionals[0];
        byte[] gcode;
        try
        {
            gcode = File.ReadAllBytes(input);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine("cannot read G-code file: " + input);
            return ExitCode.Usage;
        }

        cancellationToken.ThrowIfCancellationRequested();
        CollisionReport report;
        try
        {
            report = ToolheadCollision.Analyze(gcode, ToolheadBox.U1, cancellationToken);
        }
        catch (ValidationInputException e)
        {
            stderr.WriteLine(e.Message);
            return ExitCode.Usage;
        }

        byte[] bytes = report.ToJson();
        if (args.Value("--out") is string outFile)
        {
            File.WriteAllBytes(outFile, bytes);
        }
        else
        {
            stdout.Write(System.Text.Encoding.UTF8.GetString(bytes));
        }

        stderr.WriteLine(string.Create(CultureInfo.InvariantCulture, $"info collide moves={report.Moves} body_hits={report.BodyHits} rod_hits={report.RodHits}"));
        return report.BodyHits + report.RodHits > 0 ? 1 : 0;
    }
}
