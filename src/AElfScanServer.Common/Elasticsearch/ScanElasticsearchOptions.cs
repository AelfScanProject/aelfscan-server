using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace AElfScanServer.Common.Elasticsearch;

public sealed class ScanElasticsearchOptions
{
    public string[] Uris { get; set; } = Array.Empty<string>();
    public string Username { get; set; }
    public string Password { get; set; }
    public double RequestTimeoutSeconds { get; set; } = 30;
    public double MaxRetryTimeoutSeconds { get; set; } = 60;

    public static ScanElasticsearchOptions Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new ScanElasticsearchOptions();
        configuration.GetSection("Elasticsearch").Bind(options);
        // Bind into a fresh object. The canonical key overrides both legacy paths, including defaults.
        var endpoints = new[] { "Elasticsearch:Uris", "Elasticsearch:Url", "ElasticUris:Uris" }
            .Where(path => configuration.GetSection(path[..path.LastIndexOf(':')]).GetChildren()
                .Any(child => string.Equals(child.Path, path, StringComparison.OrdinalIgnoreCase)))
            .Select(configuration.GetSection).FirstOrDefault();
        options.Uris = endpoints?.GetChildren().Select(node => node.Value).ToArray() ?? Array.Empty<string>();
        return options;
    }

    internal IReadOnlyCollection<Uri> Validate()
    {
        if (string.IsNullOrWhiteSpace(Username) || Username.Contains(':') || Username.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(Password))
            throw Invalid("Elasticsearch requires Username and Password from deployment secrets.");
        if (Uris == null || Uris.Length == 0)
            throw Invalid("Elasticsearch:Uris must contain at least one explicit endpoint.");
        if (!double.IsFinite(RequestTimeoutSeconds) || RequestTimeoutSeconds <= 0 || RequestTimeoutSeconds > 300 ||
            !double.IsFinite(MaxRetryTimeoutSeconds) || MaxRetryTimeoutSeconds < RequestTimeoutSeconds || MaxRetryTimeoutSeconds > 300)
            throw Invalid("Elasticsearch timeouts must be positive, at most 300 seconds, with retry timeout at least request timeout.");
        var nodes = new List<Uri>();
        foreach (var endpoint in Uris)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw Invalid("Elasticsearch endpoints must use HTTPS without embedded credentials, queries or fragments.");
            nodes.Add(uri);
        }
        return nodes;
    }

    private static OptionsValidationException Invalid(string message) => new("Elasticsearch",
        typeof(ScanElasticsearchOptions), new[] { $"{message} TraceId={Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")}" });
}
