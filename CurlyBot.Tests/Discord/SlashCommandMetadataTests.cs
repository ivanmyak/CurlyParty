using System.Reflection;
using CurlyBot.DiscordBot.Commands;
using Discord.Interactions;

namespace CurlyBot.Tests.Discord;

public sealed class SlashCommandMetadataTests
{
    [Fact]
    public void SlashCommandsAndOptions_RespectDiscordLengthLimits()
    {
        var moduleType = typeof(PlayThisModule);
        foreach (var type in moduleType.Assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var command = method.GetCustomAttribute<SlashCommandAttribute>();
                if (command is not null)
                {
                    Assert.True(command.Name.Length <= 32, $"{type.Name}.{method.Name}: имя команды длиннее 32 символов");
                    Assert.True(command.Description.Length <= 100, $"{type.Name}.{method.Name}: описание команды длиннее 100 символов");
                }

                foreach (var parameter in method.GetParameters())
                {
                    var summary = parameter.GetCustomAttribute<SummaryAttribute>();
                    if (summary is not null)
                    {
                        Assert.True(summary.Description.Length <= 100, $"{type.Name}.{method.Name}.{parameter.Name}: описание параметра длиннее 100 символов");
                    }
                }
            }
        }
    }
}
