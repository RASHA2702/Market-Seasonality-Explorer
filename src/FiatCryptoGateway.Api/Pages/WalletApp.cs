using System.Diagnostics.CodeAnalysis;
using FiatCryptoGateway.Api.Checkout;
using FiatCryptoGateway.Application.Wallets;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

namespace FiatCryptoGateway.Api.Pages;

/// <summary>Where the gateway finds the wallet's app for browsers. Section <c>Gateway:Wallet</c>, like the wallet's rules.</summary>
public sealed class WalletAppOptions
{
    /// <summary>
    /// The folder the app was built into, <c>app/build/web</c>. Empty (the default) means the folder <c>wallet-app</c> beside the API's own
    /// files, where the container image has it. Without either, the gateway works as ever and <c>/wallet/</c> answers 404.
    /// </summary>
    public string AppFolder { get; set; } = string.Empty;

    /// <summary>The folder to show the app from, or null if there is no app to show.</summary>
    internal string? Folder()
    {
        if (!string.IsNullOrWhiteSpace(AppFolder))
        {
            return Path.GetFullPath(AppFolder);
        }

        var beside = Path.Combine(AppContext.BaseDirectory, "wallet-app");
        return Directory.Exists(beside) ? beside : null;
    }
}

public sealed class WalletAppOptionsValidator : IValidateOptions<WalletAppOptions>
{
    private const string Setting = $"{WalletOptions.SectionName}:{nameof(WalletAppOptions.AppFolder)}";

    public ValidateOptionsResult Validate(string? name, WalletAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Folder() is not { } folder)
        {
            return ValidateOptionsResult.Success;
        }

        var page = Path.Combine(folder, WalletApp.FirstPage);
        if (!File.Exists(page))
        {
            return ValidateOptionsResult.Fail($"{Setting}: there is no app for browsers in {folder}. app/README.md says how to build it.");
        }

        // Built for another address, it would ask for its files there and never get beyond its first words.
        return File.ReadAllText(page).Contains($"<base href=\"{WalletApp.Address}/\">", StringComparison.Ordinal)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{Setting}: the app in {folder} was not built for {WalletApp.Address}/. Build it with --base-href {WalletApp.Address}/.");
    }
}

/// <summary>
/// The wallet's app for browsers, from the same address as the gateway: so it asks nobody else for anything, and no other site's page can use
/// it. These are files that anybody may have. A person's wallet opens only with the token the app holds.
/// </summary>
public static class WalletApp
{
    /// <summary>Where the app is, on the gateway's own address.</summary>
    public const string Address = "/wallet";

    internal const string FirstPage = "index.html";

    // The app's own files and the gateway's answers, and nothing else. Flutter draws the app with WebAssembly and puts styles into the page, but
    // nothing in the page comes from what somebody wrote. Each part of this is needed: the browser tests fail without it.
    private const string Policy =
        "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self'; connect-src 'self'; "
        + "manifest-src 'self'; base-uri 'self'; form-action 'none'; frame-ancestors 'none'";

    public static IServiceCollection AddWalletApp(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<WalletAppOptions>().Bind(configuration.GetSection(WalletOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<WalletAppOptions>, WalletAppOptionsValidator>();
        return services;
    }

    public static IApplicationBuilder UseWalletApp(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.ApplicationServices.GetRequiredService<IOptions<WalletAppOptions>>().Value.Folder() is not { } folder)
        {
            return app;
        }

        var files = new PhysicalFileProvider(folder);
        return app
            .UseDefaultFiles(new DefaultFilesOptions { RequestPath = Address, FileProvider = files, DefaultFileNames = [FirstPage] })
            .UseStaticFiles(new StaticFileOptions
            {
                RequestPath = Address,
                FileProvider = files,
                ContentTypeProvider = new FileTypes(),
                OnPrepareResponse = file => SetHeaders(file.Context.Response),
            });
    }

    private static void SetHeaders(HttpResponse response)
    {
        CheckoutPage.ApplySecurityHeaders(response);
        response.Headers.ContentSecurityPolicy = Policy;
        // The files keep their names from one version to the next. A browser may keep them, but asks each time whether they are still the same.
        response.Headers.CacheControl = "no-cache";
    }

    /// <summary>What the app is made of. Any other file in its folder is not given to anybody.</summary>
    private sealed class FileTypes : IContentTypeProvider
    {
        private const string Text = "text/plain; charset=utf-8";
        private const string Bytes = "application/octet-stream";

        public bool TryGetContentType(string subpath, [MaybeNullWhen(false)] out string contentType)
        {
            contentType = Path.GetFileName(subpath) == "NOTICES" // the licences of what the app is made with
                ? Text
                : Path.GetExtension(subpath) switch
                {
                    ".html" => "text/html; charset=utf-8",
                    ".css" => "text/css; charset=utf-8",
                    ".js" or ".mjs" => "text/javascript; charset=utf-8",
                    ".wasm" => "application/wasm",
                    ".json" => "application/json",
                    ".png" => "image/png",
                    ".ttf" => "font/ttf",
                    ".otf" => "font/otf",
                    ".txt" => Text,
                    ".bin" or ".frag" => Bytes,
                    _ => null,
                };
            return contentType is not null;
        }
    }
}
