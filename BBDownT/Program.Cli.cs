using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using static BBDownT.Core.Entity.Entity;
using static BBDownT.BBDownTUtil;
using static BBDownT.BBDownTDownloadUtil;
using static BBDownT.Core.Parser;
using static BBDownT.Core.Logger;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using BBDownT.Core;
using BBDownT.Core.Util;
using System.CommandLine.Builder;
using System.CommandLine.Invocation;
using BBDownT.Core.Entity;
using System.Globalization;
using AudioMaterial = BBDownT.Core.Entity.Entity.AudioMaterial;

namespace BBDownT;

partial class Program
{
    private static void Console_CancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        LogWarn("Force Exit...");
        try
        {
            Console.ResetColor();
            Console.CursorVisible = true;
            if (!OperatingSystem.IsWindows())
                System.Diagnostics.Process.Start("stty", "echo");
        }
        catch { }
        Environment.Exit(130);
    }

    public static Task<int> Main(params string[] args)
    {
        if (args is not ["--update"])
        {
            Console.CancelKeyPress += Console_CancelKeyPress;
        }
        return InvokeCommandLineAsync(
            args,
            RunApp,
            () => LegacyLocalFileMigration.Run(APP_DIR),
            BBDownTSelfUpdater.RunAsync,
            BBDownTIntlLoginUtil.RunAsync);
    }

    internal static async Task<int> InvokeCommandLineAsync(
        string[] args,
        Func<MyOption, Task> runApp,
        Func<int> migrate,
        Func<Task<int>>? update = null,
        Func<bool, Task<int>>? loginIntl = null,
        Func<Task<int>>? login = null,
        Func<Task<int>>? loginTv = null)
    {
        var rootCommand = CommandLineInvoker.GetRootCommand(runApp);
        var updateOption = new Option<bool>("--update", "将独立可执行程序更新到最新版本（测试版可更新到同版本号的后续测试版）；需单独使用")
        {
            Arity = ArgumentArity.Zero
        };
        const string updateUsageError = "--update需要单独使用，不能与视频地址或其他参数一起传入";
        updateOption.AddValidator(result =>
        {
            if (!result.IsImplicit) result.ErrorMessage = updateUsageError;
        });
        rootCommand.AddOption(updateOption);
        var migrateOption = new Option<bool>("--migrate", "手动迁移程序目录中的旧版BBDown配置、登录文件和下载记录")
        {
            Arity = ArgumentArity.Zero
        };
        const string migrationUsageError = "--migrate需要单独使用，不能与视频地址或其他参数一起传入";
        migrateOption.AddValidator(result =>
        {
            if (!result.IsImplicit) result.ErrorMessage = migrationUsageError;
        });
        rootCommand.AddOption(migrateOption);
        Command loginCommand = new(
            "login",
            "通过APP扫描二维码以登录您的WEB账号");
        rootCommand.AddCommand(loginCommand);
        Command loginTVCommand = new(
            "logintv",
            "通过APP扫描二维码以登录您的TV账号");
        rootCommand.AddCommand(loginTVCommand);
        var loginIntlCommand = new Command("loginintl", "登录国际站 BiliBili（Bstation），默认使用国际版 App 扫码");
        var importIntlCookie = new Option<bool>(["--cookie", "--import-cookie"], "手动输入并保存国际站 Cookie（输入不回显）")
        {
            Arity = ArgumentArity.Zero
        };
        loginIntlCommand.AddOption(importIntlCookie);
        loginIntlCommand.SetHandler(async context =>
        {
            context.ExitCode = await (loginIntl ?? BBDownTIntlLoginUtil.RunAsync)(context.ParseResult.GetValueForOption(importIntlCookie));
        });
        rootCommand.AddCommand(loginIntlCommand);
        var serverUrlOpt = new Option<string>(
            ["--listen", "-l"],
            description: "服务器监听url");
        var serverTokenOpt = new Option<string>(
            ["--api-token"],
            description: "服务器API鉴权Token，监听非本机地址且未配置时会自动生成");
        var serverAllowAria2cArgsOpt = new Option<bool>(
            ["--server-allow-aria2c-args"],
            description: "允许服务器任务传入aria2c附加参数");
        var serverAllowCustomOutputOpt = new Option<bool>(
            ["--server-allow-custom-output"],
            description: "允许服务器任务自定义工作目录和绝对/上级输出路径");
        var serverAllowCustomNetworkHostsOpt = new Option<bool>(
            ["--server-allow-custom-network-hosts"],
            description: "允许服务器任务自定义解析和下载相关Host");
        var serverAllowPrivateCallbacksOpt = new Option<bool>(
            ["--server-allow-private-callbacks"],
            description: "允许服务器任务回调内网或本机地址");
        var serverDownloadRootOpt = new Option<string>(
            ["--server-download-root"],
            description: "服务器下载根目录，默认使用当前工作目录");
        var serverMaxQueueOpt = new Option<int>(
            ["--server-max-queue"],
            description: "服务器任务队列最大长度，默认100");
        var serverMaxFinishedOpt = new Option<int>(
            ["--server-max-finished"],
            description: "服务器最多保留的已完成任务数，默认1000");
        var serverFinishedRetentionHoursOpt = new Option<int>(
            ["--server-finished-retention-hours"],
            description: "服务器已完成任务保留小时数，默认24");
        var allowInsecureTlsOpt = new Option<bool>(
            ["--allow-insecure-tls"],
            description: "允许忽略TLS证书错误");
        var cookieAllowedDomainsOpt = new Option<string>(
            ["--cookie-allowed-domains"],
            description: "允许携带Cookie的域名列表，用逗号分隔");
        var maxGrpcMessageMbOpt = new Option<int>(
            ["--max-grpc-message-mb"],
            description: "gRPC响应最大解压大小(MiB)，默认64");
        rootCommand.AddGlobalOption(serverTokenOpt);
        Command runAsServerCommand = new(
                "serve",
                "以服务器模式运行")
            { serverUrlOpt, serverAllowAria2cArgsOpt, serverAllowCustomOutputOpt, serverAllowCustomNetworkHostsOpt, serverAllowPrivateCallbacksOpt, serverDownloadRootOpt, serverMaxQueueOpt, serverMaxFinishedOpt, serverFinishedRetentionHoursOpt, allowInsecureTlsOpt, cookieAllowedDomainsOpt, maxGrpcMessageMbOpt };
        runAsServerCommand.SetHandler(context => StartServer(
            context.ParseResult.GetValueForOption(serverUrlOpt),
            context.ParseResult.GetValueForOption(serverTokenOpt),
            context.ParseResult.GetValueForOption(serverAllowAria2cArgsOpt),
            context.ParseResult.GetValueForOption(serverAllowCustomOutputOpt),
            context.ParseResult.GetValueForOption(serverAllowCustomNetworkHostsOpt),
            context.ParseResult.GetValueForOption(serverAllowPrivateCallbacksOpt),
            context.ParseResult.GetValueForOption(serverDownloadRootOpt),
            context.ParseResult.GetValueForOption(serverMaxQueueOpt),
            context.ParseResult.GetValueForOption(serverMaxFinishedOpt),
            context.ParseResult.GetValueForOption(serverFinishedRetentionHoursOpt),
            context.ParseResult.GetValueForOption(allowInsecureTlsOpt),
            context.ParseResult.GetValueForOption(cookieAllowedDomainsOpt),
            context.ParseResult.GetValueForOption(maxGrpcMessageMbOpt),
            context.ParseResult.GetValueForOption(CommandLineInvoker.Debug)));
        rootCommand.AddCommand(runAsServerCommand);
        rootCommand.Description = "BBDownT是一个免费且便捷高效的哔哩哔哩下载/解析软件.";
        rootCommand.TreatUnmatchedTokensAsErrors = true;

        //WEB登录
        loginCommand.SetHandler(async context =>
        {
            context.ExitCode = await (login ?? BBDownTLoginUtil.LoginWEB)();
        });

        //TV登录
        loginTVCommand.SetHandler(async context =>
        {
            context.ExitCode = await (loginTv ?? BBDownTLoginUtil.LoginTV)();
        });

        var parser = new CommandLineBuilder(rootCommand)
            .UseDefaults()
            .EnablePosixBundling(false)
            .UseExceptionHandler((ex, context) =>
            {
                LogError(Config.DEBUG_LOG ? RedactSensitiveText(ex.ToString()) : ErrorText.Describe(ex));
                try { Console.CursorVisible = true; } catch { }
                Thread.Sleep(3000);
                Environment.Exit(1);
            }, 1)
            .Build();

        // Let the built-in version middleware run before required-URL checks.
        // A standalone version query must not migrate or load user files.
        if (args.Length == 1 && args[0] == "--version")
        {
            return await parser.InvokeAsync(args);
        }

        if (args.Any(arg => arg == "-update"))
        {
            Console.Error.WriteLine("无法识别选项 '-update'，请使用 '--update'");
            return 1;
        }

        if (args.Length == 1 && args[0] == "--update")
        {
            if (update is null)
            {
                Console.Error.WriteLine("当前命令入口未配置更新程序");
                return 1;
            }
            return await update();
        }

        if (args.Length == 1 && args[0] == "--migrate")
        {
            return migrate();
        }

        var newArgsList = new List<string>();
        var commandLineResult = rootCommand.Parse(args);

        if (commandLineResult.FindResultFor(updateOption) is { IsImplicit: false })
        {
            Console.Error.WriteLine(updateUsageError);
            return 1;
        }

        if (commandLineResult.FindResultFor(migrateOption) is { IsImplicit: false })
        {
            Console.Error.WriteLine(migrationUsageError);
            return 1;
        }

        //显式抛出异常
        if (commandLineResult.Errors.Any())
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine(RedactSensitiveText(CommandLineLogSanitizer.SanitizeText(commandLineResult.Errors.First().Message)));
            Console.ResetColor();
            Console.Error.WriteLine($"请使用 BBDownT --help 查看帮助");
            return 1;
        }

        Config.DEBUG_LOG = commandLineResult.GetValueForOption(CommandLineInvoker.Debug);

        if (commandLineResult.CommandResult.Command.Name == "loginintl")
        {
            if (!args.Any(argument => argument is "--help" or "-h" or "-?"))
                return await parser.InvokeAsync(args);
            var parentSymbols = rootCommand.Arguments.Cast<Symbol>().Concat(rootCommand.Options)
                .Where(symbol => symbol.Name is not "help" and not "debug")
                .Select(symbol => (Symbol: symbol, WasHidden: symbol.IsHidden)).ToArray();
            try
            {
                foreach (var state in parentSymbols) state.Symbol.IsHidden = true;
                return await parser.InvokeAsync(args);
            }
            finally
            {
                foreach (var state in parentSymbols) state.Symbol.IsHidden = state.WasHidden;
            }
        }

        if (commandLineResult.CommandResult.Command != rootCommand)
        {
            // 服务器模式需要完整的arg列表
            if (commandLineResult.CommandResult.Command.Name.ToLower() == "serve")
            {
                newArgsList.AddRange(args);
                if (!BBDownTConfigParser.HandleConfig(newArgsList, rootCommand, "serve"))
                {
                    return 1;
                }
                return await parser.InvokeAsync(newArgsList.ToArray());
            }
            newArgsList.Add(commandLineResult.CommandResult.Command.Name);
            return await parser.InvokeAsync(newArgsList.ToArray());
        }

        foreach (var a in commandLineResult.CommandResult.Children.OfType<ArgumentResult>())
        {
            newArgsList.Add(a.Tokens[0].Value);
        }
        foreach (var o in CommandLineOptionOrder.ByAppearance(
            commandLineResult.CommandResult.Children.OfType<OptionResult>(),
            args))
        {
            newArgsList.AddRange(CommandLineOptionOrder.Arguments(o));
        }

        Console.BackgroundColor = ConsoleColor.DarkBlue;
        Console.ForegroundColor = ConsoleColor.White;
        var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version!;
        var version = BBDownTSelfUpdater.CurrentVersion()?.ToString() ?? $"{ver.Major}.{ver.Minor}.{ver.Build}";
        Console.Write($"BBDownT version {version}, Bilibili Downloader.\r\n");
        Console.ResetColor();
        Console.Write("遇到问题请首先到以下地址查阅有无相关信息：\r\nhttps://github.com/LOVAHE/BBDownT/issues\r\n");
        Console.WriteLine();

        //处理配置文件
        if (!BBDownTConfigParser.HandleConfig(newArgsList, rootCommand))
        {
            return 1;
        }

        return await parser.InvokeAsync(newArgsList.ToArray());
    }

    private static Task RunApp(MyOption myOption)
    {
        //检测更新
        _ = CheckUpdateAsync();
        return DoWorkAsync(myOption);
    }

    private static void StartServer(
        string? listenUrl,
        string? apiToken,
        bool allowAria2cArgs,
        bool allowCustomOutput,
        bool allowCustomNetworkHosts,
        bool allowPrivateCallbacks,
        string? downloadRoot,
        int maxQueueLength,
        int maxFinishedTasks,
        int finishedRetentionHours,
        bool allowInsecureTls,
        string? cookieAllowedDomains,
        int maxGrpcMessageMb,
        bool debug)
    {
        Config.DEBUG_LOG = ServerDebug = debug;
        var defaultListenUrl = "http://127.0.0.1:23333";
        var actualListenUrl = string.IsNullOrEmpty(listenUrl) ? defaultListenUrl : listenUrl;
        ApplyServeSecurityOptions(allowInsecureTls, cookieAllowedDomains, maxGrpcMessageMb);
        var defaults = new BBDownTServerOptions();
        var serverOptions = defaults with
        {
            AllowAria2cArgs = allowAria2cArgs,
            AllowCustomOutput = allowCustomOutput,
            AllowCustomNetworkHosts = allowCustomNetworkHosts,
            AllowPrivateCallbacks = allowPrivateCallbacks,
            DownloadRoot = string.IsNullOrWhiteSpace(downloadRoot) ? defaults.DownloadRoot : downloadRoot,
            MaxQueueLength = maxQueueLength > 0 ? maxQueueLength : defaults.MaxQueueLength,
            MaxFinishedTasks = maxFinishedTasks > 0 ? maxFinishedTasks : defaults.MaxFinishedTasks,
            FinishedTaskRetentionSeconds = finishedRetentionHours > 0
                ? finishedRetentionHours * 60L * 60L
                : defaults.FinishedTaskRetentionSeconds
        };
        //检测更新
        _ = CheckUpdateAsync();
        var server = new BBDownTApiServer(serverOptions);
        server.SetUpServer();
        server.Run(actualListenUrl, apiToken);
    }

    private static void ApplyServeSecurityOptions(bool allowInsecureTls, string? cookieAllowedDomains, int maxGrpcMessageMb)
    {
        Config.ALLOW_INSECURE_TLS = allowInsecureTls;
        if (!string.IsNullOrWhiteSpace(cookieAllowedDomains))
        {
            Config.COOKIE_ALLOWED_DOMAINS = cookieAllowedDomains
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToArray();
        }
        if (maxGrpcMessageMb > 0)
        {
            Config.MAX_GRPC_MESSAGE_BYTES = checked(maxGrpcMessageMb * 1024 * 1024);
        }
    }

    private static async Task DoWorkAsync(MyOption myOption)
    {
        try
        {
            await ExecuteWorkAsync(myOption);
        }
        catch (Exception e)
        {
            PrintFailure(e);
            Thread.Sleep(1);
            Environment.Exit(1);
        }
    }

    internal static string PrintFailure(Exception e, string? header = null)
    {
        var description = ErrorText.Describe(e);
        Console.BackgroundColor = ConsoleColor.Red;
        Console.ForegroundColor = ConsoleColor.White;
        if (header is not null) Console.WriteLine(header);
        Console.Write($"{(Config.DEBUG_LOG ? RedactSensitiveText(e.ToString()) : description)}{Environment.NewLine}");
        if (ErrorText.SuggestsUpdate(e)) Console.Write("请尝试升级到最新版本后重试!");
        Console.ResetColor();
        Console.WriteLine();
        return description;
    }
}
