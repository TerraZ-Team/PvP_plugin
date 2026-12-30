using System.Globalization;
using System.Text.RegularExpressions;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.PluginSdk;

namespace PvPArenas;

public sealed partial class ArenasPlugin
{
    private const string ArenaSyntax = "arena list | info <арена> | create <арена> <ffa|duel> <регион> | region <арена> <регион> | safe <арена> <регион|off> | " +
        "spawn <арена> [a|b] | on|off <арена> | delete <арена> | portal add <портал> <регион> <ffa-арена|queue|lobby> | portal delete <портал> | portal list | lobby | bypass";
    private const string DuelSyntax = "duel <игрок> [1|3|5|7] | duel + | duel - | duel leave";
    private const string TournamentSyntax = "tour | tour join | tour leave";
    private const string TournamentAdminSyntax = TournamentSyntax + " | tour create [bo] [минуты] | tour start | tour cancel | tour schedule [add <день|daily> <ЧЧ:ММ> [bo] | delete <номер>]";
    private const string BalanceSyntax = "balance list [страница] | show <предмет> | set <предмет> <параметр> <значение> | reset <предмет> [параметр] | history [предмет]. " +
        "Предмет: id, [i:id], . (в руке) или p:id для снаряда. Параметры: damage, crit, dealt, taken, knockback, usetime, shootspeed, scale, ban";
    private const int PageSize = 10, MaxHistory = 500;
    private static readonly string[] TopKinds = ["rating", "level", "tournament", "kills", "wins"];

    private void RegisterCommands()
    {
        Register("arena", AdminPermission, ArenaCommand, [], ArenaSyntax);
        Register("balance", AdminPermission + ".balance", BalanceCommand, ["bal"], BalanceSyntax);
        Register("season", AdminPermission + ".season", SeasonCommand, [], "season | season <номер> | season new confirm");
        Register("duel", "", DuelCommand, ["dual", "d"], DuelSyntax);
        Register("queue", "", QueueCommand, ["q"], "queue [on|off]");
        Register("tournament", "", TournamentCommand, ["tour"], TournamentSyntax);
        Register("stats", "", StatsCommand, ["rank"], "stats [игрок]");
        Register("top", "", TopCommand, [], $"top [{string.Join('|', TopKinds)}]");
        Register("tag", "", TagCommand, ["tags"], $"tag [{string.Join(' ', TagNames.Keys)}] | tag off | tag default");
        Register("lobby", "", LobbyCommand, [], "lobby");
        Commands.Register("kit", "", KitCommandAsync, allowServer: false, syntax: "kit | kit <пак> | kit back");
    }

    /// <summary>Commands arrive on different threads, while the state belongs to the game thread.</summary>
    private void Register(string name, string permission, Func<PluginCommandContext, CommandExecutionResult> handler, string[] aliases, string syntax) =>
        Commands.Register(name, permission, (command, ct) => OnGameThreadAsync(command, handler, ct), aliases, syntax: syntax);

    private async ValueTask<CommandExecutionResult> OnGameThreadAsync(PluginCommandContext command,
        Func<PluginCommandContext, CommandExecutionResult> handler, CancellationToken ct)
    {
        if (!ready) return command.Error("PvP ещё загружается, попробуй через несколько секунд.");
        var done = new TaskCompletionSource<CommandExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Tasks.Post(() =>
        {
            try { done.TrySetResult(handler(command)); }
            catch (FormatException ex) { done.TrySetResult(command.Error(ex.Message)); }
            catch (Exception ex) { done.TrySetException(ex); }
        }, "command")) return command.Error("Сервер занят, попробуй ещё раз.");
        return await done.Task.WaitAsync(ct);
    }

    private Session Caller(PluginCommandContext command) =>
        command.Player?.SessionId is { } id && sessions.TryGetValue(id.Value, out var session) ? session : throw new FormatException("Команда только для игроков.");

    private Session AccountCaller(PluginCommandContext command) =>
        Caller(command) is { Account: not 0 } session ? session : throw new FormatException("Сначала войди в аккаунт.");

    private Session Target(string name)
    {
        var found = Players.FindByNameOrSlot(name);
        if (found.Count > 1) throw new FormatException($"Подходят несколько игроков: {string.Join(", ", found.Take(5).Select(player => player.Name))}.");
        return found.Count == 1 && found[0].SessionId is { } id && sessions.TryGetValue(id.Value, out var session) ? session
            : throw new FormatException($"Игрок {name} не найден.");
    }

    private static string Key(string name) => Regex.IsMatch(name, "^[A-Za-z0-9_-]{1,32}$") ? name.ToLowerInvariant()
        : throw new FormatException("Название: до 32 латинских букв, цифр, _ и -.");

    private static int BestOf(string text) => int.TryParse(text, out int value) && Rules.IsBestOf(value) ? value
        : throw new FormatException("Формат дуэли: 1, 3, 5 или 7.");

    private int Region(string name) => (World.Regions.FindByName(name) ?? throw new FormatException($"Региона {name} нет. Создай его: /region")).Id;
    private string RegionName(int? id) => id is not { } value ? "нет" : regions.TryGetValue(value, out var region) ? region.Name : "удалён!";
    private Arena FindArena(string name) => arenas[name] ?? throw new FormatException($"Арены {name} нет.");

    private CommandExecutionResult ArenaCommand(PluginCommandContext command)
    {
        var args = command.Arguments;
        switch (args.Count == 0 ? "" : args[0].ToLowerInvariant())
        {
            case "list":
                return command.Reply(arenas.Count == 0 ? "Арен пока нет." : string.Join('\n', arenas.All.Select(item => Describe(item.Value))));
            case "info" when args.Count == 2: return command.Reply(Describe(FindArena(args[1])));
            case "create" when args.Count == 4:
            {
                string name = Key(args[1]);
                if (name is "queue" or "lobby") throw new FormatException("Это имя занято порталами.");
                if (arenas[name] is not null) throw new FormatException("Такая арена уже есть.");
                var kind = args[2].ToLowerInvariant() switch
                {
                    "ffa" => ArenaKind.Ffa, "duel" => ArenaKind.Duel, _ => throw new FormatException("Тип арены: ffa или duel.")
                };
                arenas.Set(name, new() { Name = name, Kind = kind, Region = Region(args[3]) });
                return command.Success($"Арена {name} создана. " + (kind == ArenaKind.Duel
                    ? $"Встань на места дуэлянтов и напиши /arena spawn {name} a и /arena spawn {name} b"
                    : $"Дальше: /arena safe {name} <регион> и /arena spawn {name} (место входа в сейв-зоне)"));
            }
            case "region" when args.Count == 3: return Change(FindArena(args[1]) with { Region = Region(args[2]) });
            case "safe" when args.Count == 3:
            {
                var arena = FindArena(args[1]);
                if (arena.Kind != ArenaKind.Ffa) throw new FormatException("Сейв-зона есть только у ffa-арен.");
                return Change(arena with { SafeRegion = args[2].Equals("off", StringComparison.OrdinalIgnoreCase) ? null : Region(args[2]) });
            }
            case "spawn" when args.Count is 2 or 3:
            {
                var (arena, player) = (FindArena(args[1]), Caller(command).Player);
                if (!Inside(player, arena.Region)) throw new FormatException("Встань внутри региона арены.");
                string side = args.Count == 3 ? args[2].ToLowerInvariant() : "a";
                if (side is not ("a" or "b") || arena.Kind == ArenaKind.Ffa && side == "b") return command.Usage();
                return Change(side == "a" ? arena with { SpawnA = player.Position } : arena with { SpawnB = player.Position });
            }
            case "on" or "off" when args.Count == 2: return Change(FindArena(args[1]) with { Disabled = args[0].Equals("off", StringComparison.OrdinalIgnoreCase) });
            case "delete" when args.Count == 2:
            {
                var arena = FindArena(args[1]);
                if (duels.Any(duel => duel.Arena.Name == arena.Name)) throw new FormatException("На арене идёт дуэль.");
                arenas.Remove(arena.Name);
                return command.Success("Арена удалена.");
            }
            case "portal": return PortalCommand(command);
            case "lobby":
                worldState.Set("state", State with { Lobby = Caller(command).Player.Position });
                return command.Success("Точка лобби сохранена.");
            case "bypass":
            {
                var session = Caller(command);
                session.Bypass = !session.Bypass;
                return command.Success(session.Bypass ? "Правила арен на тебя не действуют." : "Правила арен снова действуют.");
            }
            default: return command.Usage();
        }

        CommandExecutionResult Change(Arena arena)
        {
            arenas.Set(arena.Name, arena);
            return command.Success(Describe(arena));
        }
    }

    private string Describe(Arena arena)
    {
        string problem = arena.Disabled ? "выключена" : !regions.ContainsKey(arena.Region) ? "нет региона"
            : arena.SpawnA is null ? "нет спавна" : arena.Kind == ArenaKind.Duel && arena.SpawnB is null ? "нет спавна b" : "работает";
        return $"{arena.Name} ({(arena.Kind == ArenaKind.Duel ? "дуэль" : "ffa")}): {problem}, регион {RegionName(arena.Region)}" +
            (arena.Kind == ArenaKind.Ffa ? $", сейв-зона {RegionName(arena.SafeRegion)}" : "");
    }

    private CommandExecutionResult PortalCommand(PluginCommandContext command)
    {
        var args = command.Arguments;
        switch (args.Count < 2 ? "" : args[1].ToLowerInvariant())
        {
            case "add" when args.Count == 5:
                string target = args[4].ToLowerInvariant();
                if (target is not ("queue" or "lobby") && FindArena(target).Kind != ArenaKind.Ffa) throw new FormatException("Портал ведёт на ffa-арену, в queue или в lobby.");
                portals.Set(Key(args[2]), new() { Name = Key(args[2]), Region = Region(args[3]), Target = target });
                return command.Success($"Портал {Key(args[2])} готов.");
            case "delete" when args.Count == 3: return portals.Remove(args[2]) ? command.Success("Портал удалён.") : command.Error("Такого портала нет.");
            case "list":
                return command.Reply(portals.Count == 0 ? "Порталов пока нет." : string.Join('\n', portals.All.Select(item =>
                    $"{item.Value.Name}: регион {RegionName(item.Value.Region)} → {item.Value.Target}")));
            default: return command.Usage();
        }
    }

    private CommandExecutionResult DuelCommand(PluginCommandContext command)
    {
        var session = AccountCaller(command);
        var args = command.Arguments;
        switch (args.Count == 0 ? "" : args[0].ToLowerInvariant())
        {
            case "": return command.Usage();
            case "+": return command.Reply(Answer(session, true));
            case "-": return command.Reply(Answer(session, false));
            case "leave" when session.Duel is { } duel:
                Advance(duel, duel.Match.Forfeit(duel.SideOf(session)));
                return command.Reply("Ты сдался.");
        }
        int bestOf = args.Count > 1 ? BestOf(args[^1]) : 3;
        var target = Target(args.Count > 1 ? string.Join(' ', args.SkipLast(1)) : args[0]);
        return Challenge(session, target, bestOf) is { } problem ? command.Error(problem)
            : command.Success($"Вызов отправлен: {target.Player.Name}, bo{bestOf}{(GapAllowsRating(session, target) ? "" : ", без рейтинга из-за большой разницы")}.");
    }

    private CommandExecutionResult QueueCommand(PluginCommandContext command)
    {
        var session = AccountCaller(command);
        bool leave = command.Arguments.Count == 0 ? queue.Any(item => item.Session == session) : command.Arguments[0].ToLowerInvariant() switch
        {
            "on" => false, "off" => true, _ => throw new FormatException("queue on или queue off")
        };
        if (leave) return LeaveQueue(session) ? command.Success("Ты вышел из очереди.") : command.Error("Тебя нет в очереди.");
        return JoinQueue(session) is { } problem ? command.Error(problem) : command.Success($"Ты в очереди на дуэль. Всего ждут: {queue.Count}.");
    }

    private CommandExecutionResult TournamentCommand(PluginCommandContext command)
    {
        var args = command.Arguments;
        string action = args.Count == 0 ? "" : args[0].ToLowerInvariant();
        switch (action)
        {
            case "": return command.Reply(DescribeTournament());
            case "join" or "leave":
            {
                var session = AccountCaller(command);
                if (tournament is not { Bracket: null } open) return command.Error("Регистрация сейчас закрыта.");
                if (action == "leave") return open.Players.Remove(session.Account) ? command.Success("Запись отменена.") : command.Error("Ты не записан.");
                if (!open.Players.TryAdd(session.Account, session.Player.Name)) return command.Error("Ты уже записан.");
                return command.Success($"Ты записан на турнир. Участников: {open.Players.Count}.");
            }
        }
        if (!command.HasPermission(AdminPermission + ".tournament")) return command.Usage();
        switch (action)
        {
            case "create":
            {
                if (tournament is not null) throw new FormatException("Турнир уже идёт.");
                int minutes = Config.TournamentRegistrationMinutes;
                if (args.Count > 2 && (!int.TryParse(args[2], out minutes) || minutes is < 1 or > 1440)) throw new FormatException("Регистрация: от 1 до 1440 минут.");
                OpenTournament(args.Count > 1 ? BestOf(args[1]) : 3, minutes);
                return command.Success("Регистрация открыта.");
            }
            case "start":
                if (tournament is not { Bracket: null } open) throw new FormatException("Нет турнира с открытой регистрацией.");
                StartTournament(open);
                return command.Success("Готово.");
            case "cancel": return command.Reply(CancelTournament());
            case "schedule" when args.Count == 1: return command.Reply(State.Schedule.Length == 0 ? "Расписание пустое." : DescribeSchedule());
            case "schedule" when args.Count >= 4 && args[1] == "add":
            {
                DayOfWeek? day = args[2].Equals("daily", StringComparison.OrdinalIgnoreCase) ? null
                    : Enum.TryParse(args[2], true, out DayOfWeek parsed) && Enum.IsDefined(parsed) ? parsed : throw new FormatException("День: monday … sunday или daily.");
                if (!TimeOnly.TryParseExact(args[3], ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) throw new FormatException("Время: ЧЧ:ММ.");
                var item = new ScheduledTournament(day, time.ToString("HH:mm", CultureInfo.InvariantCulture), args.Count > 4 ? BestOf(args[4]) : 3);
                worldState.Set("state", State with { Schedule = [.. State.Schedule, item] });
                return command.Success("В это время откроется регистрация:\n" + DescribeSchedule());
            }
            case "schedule" when args.Count == 3 && args[1] == "delete" && int.TryParse(args[2], out int number) && number >= 1 && number <= State.Schedule.Length:
                worldState.Set("state", State with { Schedule = [.. State.Schedule.Where((_, i) => i != number - 1)] });
                return command.Success("Удалено.");
            default: return PluginReply.Usage(TournamentAdminSyntax);
        }
    }

    private CommandExecutionResult StatsCommand(PluginCommandContext command)
    {
        if (command.Arguments.Count == 0) return command.Reply(Describe(ProfileOf(AccountCaller(command))!));
        string name = string.Join(' ', command.Arguments);
        var saved = profiles.All.Select(item => item.Value).FirstOrDefault(profile => profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return (saved ?? ProfileOf(Target(name))) is { } found ? command.Reply(Describe(found)) : command.Error("Игрок ещё не вошёл в аккаунт.");
    }

    private CommandExecutionResult TopCommand(PluginCommandContext command)
    {
        string kind = command.Arguments.Count == 0 ? "rating" : command.Arguments[0].ToLowerInvariant();
        if (!TopKinds.Contains(kind)) return command.Usage();
        var top = Top(kind).Take(10).ToArray();
        return command.Reply(top.Length == 0 ? "Пока никого." : $"Топ {kind}, сезон {State.Season}:\n" + string.Join('\n', top.Select((item, i) => $"{i + 1}. {item.Name}: {item.Value}")));
    }

    private CommandExecutionResult TagCommand(PluginCommandContext command)
    {
        var session = AccountCaller(command);
        var profile = ProfileOf(session)!;
        var args = command.Arguments;
        if (args.Count == 0)
            return command.Reply("Сейчас: " + string.Join(' ', profile.Tags ?? DefaultTags) + "\nНапиши нужные теги по порядку: " +
                string.Join(", ", TagNames.Select(tag => $"{tag.Key} ({tag.Value})")) + "\nПример: /tag winner rating level. Убрать все: /tag off");
        string[]? chosen = args[0].ToLowerInvariant() switch
        {
            "off" => [],
            "default" => null,
            _ => [.. args.Select(tag => TagNames.ContainsKey(tag) ? tag.ToLowerInvariant() : throw new FormatException($"Тега {tag} нет. Есть: {string.Join(", ", TagNames.Keys)}.")).Distinct()]
        };
        Save(session, profile with { Tags = chosen });
        string shown = tags[session.Id];
        return command.Success(shown.Length == 0 ? "Теги скрыты." : $"Теперь ник выглядит так: {shown}{session.Player.Name}");
    }

    private CommandExecutionResult LobbyCommand(PluginCommandContext command)
    {
        var session = Caller(command);
        if (State.Lobby is not { } lobby) return command.Error("Точка лобби не задана.");
        if (session.Duel is not null || session.WantPvp || session.Player.IsDead) return command.Error("Во время боя нельзя.");
        _ = session.Player.TeleportAsync(lobby);
        return command.Success("Ты в лобби.");
    }

    private CommandExecutionResult SeasonCommand(PluginCommandContext command)
    {
        var args = command.Arguments;
        if (args.Count == 0) return command.Reply($"Идёт сезон {State.Season}, начался {State.SeasonStarted:dd.MM.yyyy}. Итоги прошлых: /season <номер>. Начать новый: /season new confirm");
        if (args is ["new", "confirm"])
        {
            int season = StartSeason();
            Broadcast($"Начался сезон {season}! Рейтинг сдвинут к 1000, уровни сохранены.");
            return command.Success("Готово.");
        }
        if (!int.TryParse(args[0], out int number)) return command.Usage();
        return seasons[number.ToString("D4")] is { } result
            ? command.Reply($"Сезон {number}, {result.Started:dd.MM.yyyy} — {result.Ended:dd.MM.yyyy}\nРейтинг: {string.Join(", ", result.Rating)}\nТурниры: {string.Join(", ", result.Tournaments)}")
            : command.Error("Итогов такого сезона нет.");
    }

    private async ValueTask<CommandExecutionResult> KitCommandAsync(PluginCommandContext command, CancellationToken ct)
    {
        Session? session = null;
        Func<ValueTask<string>>? work = null;
        var reply = await OnGameThreadAsync(command, context =>
        {
            session = AccountCaller(context);
            var args = context.Arguments;
            bool admin = context.HasPermission(AdminPermission + ".kit");
            if (args.Count == 0)
                return context.Reply((kits.Count == 0 ? "Паков пока нет." : "Паки: " + string.Join(", ", kits.All.Select(item => item.Key).Order())) +
                    (admin ? "\nСохранить свой инвентарь как пак: /kit save <имя>. Удалить: /kit delete <имя>" : ""));
            string action = args[0].ToLowerInvariant();
            if (admin && args.Count == 2 && action == "delete") return kits.Remove(args[1]) ? context.Success("Пак удалён.") : context.Error("Такого пака нет.");
            if (session.Busy) return context.Error("Инвентарь ещё меняется, попробуй через секунду.");
            if (admin && args.Count == 2 && action == "save")
            {
                string name = Key(args[1]);
                if (name is "back" or "save" or "delete") return context.Error("Это имя занято командой.");
                work = () => SaveKitAsync(session, name, ct);
                return default;
            }
            if (session.WantPvp || session.Duel is not null || session.Player.IsDead) return context.Error("Паки меняются только в лобби или в сейв-зоне.");
            var kit = action == "back" ? null : kits[action] ?? throw new FormatException($"Пака {args[0]} нет. Список: /kit");
            work = () => ApplyKitAsync(session, kit, ct);
            return default;
        }, ct);
        return work is null ? reply : command.Reply(await work());
    }

    /// <summary>Accepts an id, a chat item tag, "." for the held item or p:id for a projectile.</summary>
    private string BalanceKey(PluginCommandContext command, string text)
    {
        if (text == ".") return Caller(command).Held is > 0 and var held ? BalanceMath.ItemKey(held) : throw new FormatException("Возьми предмет в руку.");
        var match = Regex.Match(text, @"^(?:\[i(?:/[^:\]]*)?:(\d+)\]|p:(\d+)|(\d+))$", RegexOptions.IgnoreCase);
        if (match.Groups[2] is { Success: true, Value: var shot } && int.TryParse(shot, out int projectile) && projectile > 0) return BalanceMath.ProjectileKey(projectile);
        string id = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[3].Value;
        return int.TryParse(id, out int item) && item is > 0 and <= short.MaxValue ? BalanceMath.ItemKey(item)
            : throw new FormatException("Предмет: id, тег [i:id] из чата (Alt+клик), . для предмета в руке или p:id для снаряда.");
    }

    private static string BalanceTitle(string key) => key.Split(':') is ["item", var id] ? $"[i:{id}] ({id})" : "Снаряд " + key.Split(':')[1];

    private CommandExecutionResult BalanceCommand(PluginCommandContext command)
    {
        var args = command.Arguments;
        switch (args.Count == 0 ? "" : args[0].ToLowerInvariant())
        {
            case "list":
            {
                int page = args.Count > 1 && int.TryParse(args[1], out int number) ? Math.Max(1, number) : 1;
                var lines = balance.All.OrderBy(item => item.Key).Skip((page - 1) * PageSize).Take(PageSize).Select(item => $"{BalanceTitle(item.Key)}: {item.Value.Describe()}").ToArray();
                return command.Reply(lines.Length == 0 ? "Изменений нет." : $"Страница {page} из {(balance.Count + PageSize - 1) / PageSize}:\n" + string.Join('\n', lines));
            }
            case "show" when args.Count == 2:
            {
                string key = BalanceKey(command, args[1]);
                return command.Reply($"{BalanceTitle(key)}: {balance[key]?.Describe() ?? "без изменений"}");
            }
            case "set" when args.Count == 4:
            {
                string key = BalanceKey(command, args[1]);
                if (!BalanceRule.Fields.TryGetValue(args[2], out var field)) throw new FormatException($"Параметры: {string.Join(", ", BalanceRule.Fields.Keys)}.");
                if (key.StartsWith('p') && args[2].ToLowerInvariant() is not ("damage" or "crit" or "ban")) throw new FormatException("У снаряда можно менять damage, crit и ban.");
                if (!int.TryParse(args[3], out int value) || value < field.Min || value > field.Max) throw new FormatException($"{field.Title}: целое число от {field.Min} до {field.Max}.");
                return ChangeBalance(key, field.Set(balance[key] ?? new(), value), $"{field.Title}: {field.Get(balance[key] ?? new())?.ToString() ?? "обычно"} → {value}");
            }
            case "reset" when args.Count is 2 or 3:
            {
                string key = BalanceKey(command, args[1]);
                if (balance[key] is not { } rule) return command.Error("Этот предмет не меняли.");
                if (args.Count == 2) return ChangeBalance(key, new(), "сброшено всё");
                if (!BalanceRule.Fields.TryGetValue(args[2], out var field)) throw new FormatException($"Параметры: {string.Join(", ", BalanceRule.Fields.Keys)}.");
                return ChangeBalance(key, field.Set(rule, null), $"{field.Title}: сброшено");
            }
            case "history":
            {
                string? key = args.Count > 1 ? BalanceKey(command, args[1]) : null;
                var lines = balanceHistory.All.Where(item => key is null || item.Value.Key == key).OrderByDescending(item => item.Key).Take(PageSize)
                    .Select(item => $"{item.Value.At:dd.MM HH:mm} {item.Value.Author}: {BalanceTitle(item.Value.Key)}, {item.Value.Text}").ToArray();
                return command.Reply(lines.Length == 0 ? "История пуста." : string.Join('\n', lines));
            }
            default: return command.Usage();
        }

        CommandExecutionResult ChangeBalance(string key, BalanceRule rule, string text)
        {
            if (rule == new BalanceRule()) balance.Remove(key); else balance.Set(key, rule);
            balanceHistory.Set(DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff"), new(key, text, command.Player?.Name ?? command.Principal.Name, LocalNow()));
            foreach (string old in balanceHistory.All.Select(item => item.Key).OrderDescending().Skip(MaxHistory).ToArray()) balanceHistory.Remove(old);
            // Items with changed stats are delivered again.
            if (key.StartsWith("item:")) foreach (var session in sessions.Values) session.Issued.Remove(int.Parse(key[5..]));
            return command.Success($"{BalanceTitle(key)}: {text}.");
        }
    }
}
