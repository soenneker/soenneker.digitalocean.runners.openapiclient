using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.DigitalOcean.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.Process.Abstract;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Yaml.Abstract;
using System.Collections.Generic;

namespace Soenneker.DigitalOcean.Runners.OpenApiClient.Utils;

/// <inheritdoc cref="IFileOperationsUtil"/>
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IProcessUtil _processUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IOpenApiFixer _openApiFixer;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IYamlUtil _yamlUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil,
        IProcessUtil processUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer, IYamlUtil yamlUtil)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _processUtil = processUtil;
        _kiotaUtil = kiotaUtil;
        _openApiFixer = openApiFixer;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _yamlUtil = yamlUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}", cancellationToken: cancellationToken);

        string specificationRepositoryUrl = _configuration["DigitalOcean:SpecificationRepositoryUrl"] ?? "https://github.com/digitalocean/openapi";
        string specificationDirectory = await _gitUtil.CloneToTempDirectory(specificationRepositoryUrl, cancellationToken: cancellationToken);

        string yamlFilePath = Path.Combine(gitDirectory, "openapi.yaml");
        await _fileUtil.DeleteIfExists(yamlFilePath, cancellationToken: cancellationToken);

        string npmExecutable = await ResolveNpmExecutable(cancellationToken);
        await _processUtil.Start(npmExecutable, specificationDirectory, "ci --ignore-scripts", waitForExit: true, cancellationToken: cancellationToken);
        await _processUtil.Start(npmExecutable, specificationDirectory,
            $"run bundle -- specification/DigitalOcean-public.v2.yaml -o \"{yamlFilePath}\"", waitForExit: true, cancellationToken: cancellationToken);

        if (!await _fileUtil.Exists(yamlFilePath, cancellationToken))
            throw new InvalidOperationException("DigitalOcean OpenAPI bundle was not created.");

        await SanitizeCredentialExamples(yamlFilePath, cancellationToken);

        string targetFilePath = Path.Combine(gitDirectory, "openapi.json");
        await _fileUtil.DeleteIfExists(targetFilePath, cancellationToken: cancellationToken);
        await _yamlUtil.SaveAsJson(yamlFilePath, targetFilePath, cancellationToken: cancellationToken);
        await NormalizeKafkaIntegerLimits(targetFilePath, cancellationToken);

        string fixedFilePath = Path.Combine(gitDirectory, "openapi.fixed.json");
        await _fileUtil.DeleteIfExists(fixedFilePath, cancellationToken: cancellationToken);
        await _openApiFixer.Fix(targetFilePath, fixedFilePath, cancellationToken).NoSync();

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "DigitalOceanOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, cancellationToken).NoSync();
    }

    private async ValueTask SanitizeCredentialExamples(string yamlPath, CancellationToken cancellationToken)
    {
        string yaml = await _fileUtil.Read(yamlPath, cancellationToken: cancellationToken);
        string sanitized = Regex.Replace(yaml, @"https://hooks\.slack\.com/services/[^\s\""']+", "https://example.invalid/slack-webhook");

        if (!ReferenceEquals(yaml, sanitized))
            await _fileUtil.Write(yamlPath, sanitized, cancellationToken: cancellationToken);
    }

    private async ValueTask NormalizeKafkaIntegerLimits(string openApiPath, CancellationToken cancellationToken)
    {
        JsonNode root = await ReadDocument(openApiPath, cancellationToken) ?? throw new InvalidOperationException("DigitalOcean OpenAPI JSON is empty.");

        JsonObject properties = root["components"]?["schemas"]?["kafka_topic_config"]?["properties"] as JsonObject
            ?? throw new InvalidOperationException("DigitalOcean KafkaTopicConfig schema was not found.");

        string[] propertyNames = ["flush_messages", "flush_ms", "max_compaction_lag_ms"];

        foreach (string propertyName in propertyNames)
        {
            JsonObject property = properties[propertyName] as JsonObject
                ?? throw new InvalidOperationException($"DigitalOcean KafkaTopicConfig.{propertyName} was not found.");

            property["format"] = "int64";
            property["default"] = long.MaxValue;
            property["example"] = long.MaxValue;
        }

        await _fileUtil.WriteAtomically(openApiPath,
            (stream, token) => new ValueTask(JsonSerializer.SerializeAsync(stream, root, SpecificationJsonContext.Default.JsonNode, token)),
            cancellationToken: cancellationToken);
    }

    private async ValueTask<string> ResolveNpmExecutable(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return "npm";

        string? searchPath = Environment.GetEnvironmentVariable("PATH");
        if (searchPath is null)
            return "npm.cmd";

        int start = 0;
        while (true)
        {
            int end = searchPath.IndexOf(Path.PathSeparator, start);
            ReadOnlySpan<char> directory = searchPath.AsSpan(start, (end < 0 ? searchPath.Length : end) - start).Trim('"');
            string path = Path.Join(directory, "npm.cmd");
            if (await _fileUtil.Exists(path, cancellationToken))
                return path;

            if (end < 0)
                break;
            start = end + 1;
        }

        return "npm.cmd";
    }

    /// <summary>
    /// Deletes generated files beneath the directory while preserving C# project files.
    /// </summary>
    /// <param name="directoryPath">Root directory whose generated contents should be removed.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>A task that completes after the targeted files have been deleted.</returns>
    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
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
                        await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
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

    private async ValueTask<JsonNode?> ReadDocument(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = _fileUtil.OpenRead(path, log: false);
        int first = stream.ReadByte();
        stream.Position = 0;
        // Retain StreamReader's UTF-16 and UTF-32 BOM support for non-UTF-8 specifications.
        if (first is 0xff or 0xfe or 0)
            return JsonNode.Parse(await _fileUtil.Read(path, log: false, cancellationToken));

        return await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private async ValueTask BuildAndPush(string gitDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(gitDirectory, "src", Constants.Library, $"{Constants.Library}.csproj");

        await _dotnetUtil.Restore(projFilePath, cancellationToken: cancellationToken);

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", false, cancellationToken: cancellationToken);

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
