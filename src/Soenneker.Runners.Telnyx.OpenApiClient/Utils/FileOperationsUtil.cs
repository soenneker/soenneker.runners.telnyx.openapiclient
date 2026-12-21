using Microsoft.Extensions.Logging;
using Soenneker.Extensions.String;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.Git.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.Runners.Telnyx.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Download.Abstract;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Runners.Telnyx.OpenApiClient.Utils;

///<inheritdoc cref="IFileOperationsUtil"/>
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IOpenApiFixer _openApiFixer;
    private readonly IFileDownloadUtil _fileDownloadUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IGitUtil gitUtil, IDotnetUtil dotnetUtil,
        IFileDownloadUtil fileDownloadUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer)
    {
        _logger = logger;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _kiotaUtil = kiotaUtil;
        _openApiFixer = openApiFixer;
        _fileDownloadUtil = fileDownloadUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}",
            cancellationToken: cancellationToken);

        string targetFilePath = Path.Combine(gitDirectory, "spec3.json");

        await _fileUtil.DeleteIfExists(targetFilePath, cancellationToken: cancellationToken);

        string? filePath = await _fileDownloadUtil.Download("https://raw.githubusercontent.com/team-telnyx/openapi/refs/heads/master/openapi/spec3.json",
            targetFilePath, fileExtension: ".json", cancellationToken: cancellationToken);

        string fixedFilePath = Path.Combine(gitDirectory, "fixed.json");

        await _openApiFixer.Fix(filePath, fixedFilePath, cancellationToken).NoSync();

        await FixSchema(fixedFilePath, cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken: cancellationToken).NoSync();

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "TelnyxOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        // await FixLoopcountNamespaces(srcDirectory, cancellationToken).NoSync();

        await GuidPatternFixer.FixDirectoryAsync(srcDirectory, _directoryUtil, _fileUtil, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, srcDirectory, cancellationToken).NoSync();
    }

    // Needed because of bug in Kiota
    //public async ValueTask FixLoopcountNamespaces(string directory, CancellationToken cancellationToken = default)
    //{
    //    const string fileName = "Loopcount.cs";

    //    string[] requiredNamespaces =
    //    [
    //        "using System;",
    //        "using System.Collections.Generic;"
    //    ];

    //    // Search for the file in the directory
    //    List<string> allFiles = await _directoryUtil.GetFilesByExtension(directory, "", true, cancellationToken);
    //    List<string> files = allFiles.Where(f => Path.GetFileName(f) == fileName).ToList();

    //    if (files.Count == 0)
    //    {
    //        _logger.LogWarning("File '{FileName}' not found in directory '{Directory}'.", fileName, directory);
    //        return;
    //    }

    //    string filePath = files[0]; // Assuming only one Loopcount.cs file
    //    List<string> lines = await _fileUtil.ReadAsLines(filePath, true, cancellationToken);

    //    // Check if any required namespaces are missing
    //    bool needsUpdate = requiredNamespaces.Any(ns => !lines.Contains(ns));

    //    if (needsUpdate)
    //    {
    //        _logger.LogInformation("Updating namespaces in {FilePath}...", filePath);
    //        string updatedContent = string.Join(Environment.NewLine, requiredNamespaces) + Environment.NewLine + string.Join(Environment.NewLine, lines);

    //        await _fileUtil.Write(filePath, updatedContent, true, cancellationToken);

    //        _logger.LogInformation("Namespaces added successfully to {FilePath}.", filePath);
    //    }
    //    else
    //    {
    //        _logger.LogInformation("All required namespaces are already present in {FilePath}.", filePath);
    //    }
    //}

    public async ValueTask DeleteAllExceptCsproj(string directoryPath, bool log = true, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
        {
            _logger.LogWarning("Directory does not exist: {DirectoryPath}", directoryPath);
            return;
        }

        try
        {
            // Delete all files except .csproj
            List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
            foreach (string file in files)
            {
                if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await _fileUtil.Delete(file, ignoreMissing: true, log: log, cancellationToken).NoSync();
                        if (log)
                            _fileDeleted(_logger, file, null);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to delete file: {FilePath}", file);
                    }
                }
            }

            // Delete all empty subdirectories
            List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
            // Process children before parents without allocating LINQ sorting buffers.
            dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
            foreach (string dir in dirs)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        await _directoryUtil.Delete(dir, cancellationToken);
                        if (log)
                            _directoryDeleted(_logger, dir, null);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to delete directory: {DirectoryPath}", dir);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while cleaning the directory: {DirectoryPath}", directoryPath);
        }
    }

    private async ValueTask FixSchema(string path, CancellationToken cancellationToken)
    {
        JsonNode? schema;
        await using (FileStream input = _fileUtil.OpenRead(path, log: false))
        {
            int first = input.ReadByte();
            input.Position = 0;
            schema = first is 0xff or 0xfe or 0
                ? JsonNode.Parse(await _fileUtil.Read(path, log: false, cancellationToken))
                : await JsonNode.ParseAsync(input, cancellationToken: cancellationToken);
        }

        if (schema is null)
            throw new InvalidOperationException("The fixed Telnyx OpenAPI document is empty.");

        NumberHealthMetricsSchemaFixer.Fix(schema);
        await _fileUtil.WriteAtomically(path,
            (stream, token) => new ValueTask(JsonSerializer.SerializeAsync(stream, schema, SpecificationJsonContext.Default.JsonNode, token)),
            log: false, cancellationToken: cancellationToken);
    }

    private async ValueTask BuildAndPush(string gitDirectory, string srcDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(srcDirectory, Constants.Library + ".csproj");

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", restore: true, cancellationToken: cancellationToken);

        if (!successful)
        {
            _logger.LogError("Build was not successful, exiting...");
            return;
        }

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");
        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}
