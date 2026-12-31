using CurlyBot.Clients;
using CurlyBot.Clients.Media;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Messaging;
using CurlyBot.Contracts.Tts;
using CurlyBot.DiscordBot.Interfaces;
using CurlyBot.DiscordBot.Services;
using CurlyBot.Messaging;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Reflection;
using System.Runtime.InteropServices;

internal class Program
{
    private static async Task Main(string[] args)
    {
        Console.WriteLine("=== ЗАПУСК СИСТЕМЫ ЗАГРУЗКИ БИБЛИОТЕК ===");

        string[] libs = { "libdave.so" };
        foreach (var lib in libs)
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, lib);
                if (!File.Exists(path))
                    path = Path.Combine(AppContext.BaseDirectory, "libs", lib);
                if (!File.Exists(path))
                    path = Path.Combine("/app", lib);

                var handle = NativeLibrary.Load(path);
                if (handle != IntPtr.Zero)
                    Console.WriteLine($"=== УСПЕХ: {lib} загружена! ===");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"=== ПРОВАЛ: {lib} не загружена: {ex.Message} ===");
            }
        }

        using IHost host = Host.CreateDefaultBuilder(args)
            .ConfigureAppConfiguration((context, config) =>
            {
                config.AddJsonFile("appsettings.json", optional: true);
                config.AddUserSecrets(Assembly.GetExecutingAssembly());
                config.AddEnvironmentVariables();
            })
            .ConfigureServices((context, services) =>
            {
                var socketConfig = new DiscordSocketConfig
                {
                    EnableVoiceDaveEncryption = true,
                    GatewayIntents = GatewayIntents.Guilds |
                                     GatewayIntents.GuildMembers |
                                     GatewayIntents.GuildVoiceStates |
                                     GatewayIntents.GuildPresences |
                                     GatewayIntents.DirectMessages
                };

                services.AddSingleton(socketConfig);
                services.AddSingleton<DiscordSocketClient>();
                services.AddSingleton(x => new InteractionService(x.GetRequiredService<DiscordSocketClient>()));

                services.AddRabbitMqMessaging(context.Configuration);
                services.AddIdentityServiceClient(context.Configuration);
                services.AddSpeechSynthesisClient(
                    context.Configuration,
                    RabbitTopology.SpeechRepliesDiscordQueue);

                services.AddRabbitMqConsumer<LinkConfirmationRequested, DiscordLinkEventsHandler>(
                    RabbitTopology.LinkConfirmationQueue(Platforms.Discord),
                    RabbitTopology.LinkConfirmationRoutingKey(Platforms.Discord));

                services.AddRabbitMqConsumer<LinkResultNotification, DiscordLinkEventsHandler>(
                    RabbitTopology.LinkResultQueue(Platforms.Discord),
                    RabbitTopology.LinkResultRoutingKey(Platforms.Discord));

                services.AddRabbitMqConsumer<SpeechDeliveryRequested, DiscordLinkEventsHandler>(
                    RabbitTopology.DeliveryQueue(Platforms.Discord),
                    RabbitTopology.DeliveryRoutingKey(Platforms.Discord));

                services.AddRabbitMqConsumer<DiscordActionRequested, DiscordActionEventsHandler>(
                    RabbitTopology.DiscordActionRequestsQueue,
                    RabbitTopology.DiscordActionRequestRoutingKey);

                services.AddSingleton(new TtsVoiceCatalog(context.Configuration["Tts:ModelsPath"]));
                services.AddSingleton<IdentityUserResolver>();
                services.AddSingleton<YouTubeMusicResolver>();
                services.AddSingleton<YandexMusicResolver>();
                services.AddSingleton<VoiceConnectionManager>();
                services.AddSingleton<MusicAnnouncementService>();
                services.AddSingleton<MusicPlayerService>();
                services.AddSingleton<MusicCommandService>();
                services.AddSingleton<PlayThisRequestService>();
                services.AddSingleton<DiscordActionRequestService>();
                services.AddSingleton<GiveMeThisService>();
                services.AddSingleton<GiveMeThisRequestService>();
                services.AddSingleton<BotVoiceMoveHandler>();
                services.AddSingleton<VoiceJoinGreetingHandler>();
                services.AddSingleton<MoveUserManager>();
                services.AddSingleton<LoggingService>();
                services.AddSingleton<LinkInteractionHandler>();
                services.AddSingleton<ChannelCleanService>();

                services.AddSingleton<ITranslate, TranslationService>();
                services.AddSingleton<IVoiceQueue, VoiceQueueService>();
                services.AddSingleton<IVoiceTemplate, VoiceTemplateService>();
                services.AddSingleton<DiscordBacklogService>();
                services.AddSingleton<VoiceRecordingService>();
                services.AddSingleton<VoiceRecordingTargetResolver>();
                services.AddSingleton<VoiceTrainingService>();
            })
            .Build();

        await RunBotAsync(host);
    }

    private static async Task RunBotAsync(IHost host)
    {
        var currentLdPath = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "";
        Environment.SetEnvironmentVariable("LD_LIBRARY_PATH", $"/app:{currentLdPath}");

        var client = host.Services.GetRequiredService<DiscordSocketClient>();
        var interactions = host.Services.GetRequiredService<InteractionService>();
        var config = host.Services.GetRequiredService<IConfiguration>();
        var linkHandler = host.Services.GetRequiredService<LinkInteractionHandler>();

        host.Services.GetRequiredService<VoiceConnectionManager>();
        host.Services.GetRequiredService<MusicAnnouncementService>().Start();
        var music = host.Services.GetRequiredService<MusicPlayerService>();
        host.Services.GetRequiredService<BotVoiceMoveHandler>();
        host.Services.GetRequiredService<VoiceJoinGreetingHandler>();
        host.Services.GetRequiredService<MoveUserManager>();
        host.Services.GetRequiredService<LoggingService>();
        host.Services.GetRequiredService<VoiceRecordingService>();

        client.Log += (msg) =>
        {
            if (msg.Exception is Discord.Net.WebSocketClosedException wsEx && wsEx.CloseCode == 4017)
            {
                Console.WriteLine("КРИТИЧЕСКАЯ ОШИБКА: Discord требует шифрование DAVE. Проверь наличие libdave.so в /usr/lib/");
            }
            Console.WriteLine(msg.ToString());
            return Task.CompletedTask;
        };

        interactions.Log += (msg) =>
        {
            Console.WriteLine(msg.ToString());
            return Task.CompletedTask;
        };

        client.Ready += async () =>
        {
            await interactions.AddModulesAsync(Assembly.GetEntryAssembly(), host.Services);
            await interactions.RegisterCommandsGloballyAsync();
            music.RestorePersistedState();
        };

        // Служба догоняющих ЛС подписывается на Ready после восстановления очередей:
        // ссылка из отставшего личного сообщения не должна попасть в очередь до восстановления.
        host.Services.GetRequiredService<DiscordBacklogService>();

        client.InteractionCreated += async (interaction) =>
        {
            if (interaction is SocketMessageComponent component &&
                component.Data.CustomId.StartsWith("link:", StringComparison.Ordinal))
            {
                await linkHandler.HandleAsync(component);
                return;
            }

            var ctx = new SocketInteractionContext(client, interaction);
            await interactions.ExecuteCommandAsync(ctx, host.Services);
        };

        string token = config["DiscordToken"] ?? throw new Exception("Missing Discord Token!");
        await client.LoginAsync(TokenType.Bot, token);
        await client.StartAsync();
        await host.RunAsync();
    }
}
