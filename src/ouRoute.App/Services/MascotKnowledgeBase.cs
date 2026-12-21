namespace ouRoute.App.Services;

public sealed record MascotTopic(
    string Id,
    string Title,
    string[] Keywords,
    string Answer,
    string[] RelatedIds);

/// <summary>
/// Offline keyword/stem knowledge base tailored to ouRoute's actual tabs, strategies,
/// TG WS Proxy, Pro subscription, Performance Mode, and troubleshooting flows.
/// </summary>
public static class MascotKnowledgeBase
{
    public static readonly IReadOnlyList<MascotTopic> Topics =
    [
        new(
            Id: "first_start",
            Title: "Первое подключение",
            Keywords: ["старт", "начать", "перв", "подключ", "включ", "как польз", "помощ", "инструкц", "привет"],
            Answer: "На главной вкладке нажми крупный переключатель в центре — запустится выбранный профиль DPI (ouCore.exe). Если сайты не открываются, нажми «Автоподбор» рядом со списком профилей или быструю команду «Надёжное подключение».",
            RelatedIds: ["auto_select", "telegram", "deep_check"]
        ),
        new(
            Id: "auto_select",
            Title: "Автоподбор стратегий",
            Keywords: ["автоподбор", "авто", "подбор", "лучш", "не открыв", "youtube", "ютуб", "discord", "дискорд", "сайт", "найти"],
            Answer: "«Автоподбор» по очереди проверяет доступные профили на 4 быстрых целях (YouTube + Discord) и останавливается на первом рабочем с 0 ошибок. Это самый быстрый способ найти стратегию под твоего провайдера.",
            RelatedIds: ["deep_check", "strategies", "tspu_dnr"]
        ),
        new(
            Id: "deep_check",
            Title: "Глубокий анализ (12 целей)",
            Keywords: ["глубок", "анализ", "проверк", "кружк", "цвет", "зелен", "желт", "красн", "оранжев", "черн", "12", "пинг", "мс"],
            Answer: "«Глубокая проверка» прогоняет все доступные профили по 12 целям (HTTP/1.1, TLS 1.2 и TLS 1.3). Кружки показывают результат:\n• Зелёный — 0 ошибок\n• Жёлтый — 1–2 ошибки\n• Оранжевый — 3–4 ошибки\n• Красный — 5–6 ошибок\n• Чёрный — 7+ ошибок.\nКнопка сортировки рядом со списком ставит лучшие профили наверх.",
            RelatedIds: ["strategies", "auto_select", "errors_reset"]
        ),
        new(
            Id: "strategies",
            Title: "Профили и сортировка",
            Keywords: ["стратег", "профил", "сортир", "список", "описан", "стрел", "выбр", "pro 1", "pro 2"],
            Answer: "В ouRoute есть 24 базовых бесплатных профиля и эксклюзивные Pro-стратегии (помечены бейджем PRO). Нажми на стрелочку справа от профиля, чтобы раскрыть его описание. Кнопка сортировки переключает порядок между обычным и «от лучших к худшим» по итогам глубокой проверки.",
            RelatedIds: ["deep_check", "tspu_dnr", "pro"]
        ),
        new(
            Id: "tspu_dnr",
            Title: "ТСПУ, ДНР и Ростелеком",
            Keywords: ["тспу", "днр", "донецк", "ростелеком", "провайд", "жестк", "жёстк", "блокир", "регион", "не грузит"],
            Answer: "При жёстком ТСПУ (например, Ростелеком или провайдеры ДНР) сначала попробуй «Глубокий анализ» и профили Pro с HostFake/BadSeq/MD5. Для Telegram в таких сетях перейди на вкладку «TG Proxy» и включи тумблер «Усиленный режим (если не подключается)» — он использует DoH и параллельный Cloudflare WS-маршрут.",
            RelatedIds: ["telegram", "deep_check", "modes"]
        ),
        new(
            Id: "telegram",
            Title: "TG WS Proxy (Telegram)",
            Keywords: ["telegram", "телеграм", "тг", "tg", "ws", "1443", "порт", "ссылк", "усилен", "mtproto"],
            Answer: "Вторая вкладка «TG Proxy» — это встроенный бесплатный нативный MTProto WebSocket-прокси (без Python и лишних .exe). Включи тумблер и нажми «Подключить в Telegram». Он работает независимо от DPI/VLESS или вместе с ними. Если порт 1443 занят другим прокси — закрой его или смени порт (например, 1444).",
            RelatedIds: ["tspu_dnr", "first_start", "errors_reset"]
        ),
        new(
            Id: "modes",
            Title: "Режимы DPI / Proxy / Smart",
            Keywords: ["режим", "dpi", "proxy", "прокси", "smart", "смарт", "vless", "reality", "pac", "туннел", "сервер", "vpn"],
            Answer: "Переключатель на главной:\n• DPI — локальный обход (бесплатно для базовых профилей).\n• Proxy (Pro) — точечный VLESS + Reality туннель + PAC только для нужных сайтов (игры и банки идут напрямую).\n• Smart (Pro) — одновременная работа DPI и Proxy.\nПункт «Авто (лучший пинг)» выбирает самый быстрый живой сервер.",
            RelatedIds: ["pro", "custom_lists", "telegram"]
        ),
        new(
            Id: "pro",
            Title: "Подписка Pro и ключи",
            Keywords: ["pro", "про", "подписк", "ключ", "актив", "купить", "цен", "rid", "корон", "отложен", "оплат", "восстанов"],
            Answer: "Pro открывает режимы Proxy/Smart и эксклюзивные Pro-стратегии (плюс золотую корону и искорки для меня!). Ключ формата OUR1-... привязан к твоему RID (в «Настройках»). Отсчёт дней начинается только после первого успешного подключения через Pro-режим или Pro-стратегию.",
            RelatedIds: ["modes", "strategies", "first_start"]
        ),
        new(
            Id: "perf_mode",
            Title: "Режим производительности",
            Keywords: ["производит", "озу", "память", "оператив", "рам", "ram", "консол", "легк", "лёгк", "фпс", "fps", "perf"],
            Answer: "В «Настройках» можно включить «Режим производительности»: отключается аналитика, включается облегчённая фильтрация WinDivert, а при подключении интерфейс полностью выгружается и остаётся только лёгкая консоль ouCore. Чтобы остановить обход и вернуть окно, нажми Q или закрой консоль.",
            RelatedIds: ["zapret_conflict", "errors_reset", "themes_updates"]
        ),
        new(
            Id: "zapret_conflict",
            Title: "Конфликт с Zapret / winws",
            Keywords: ["zapret", "запрет", "winws", "177", "код 177", "фильтр", "автозапуск", "конфликт", "друг"],
            Answer: "ouRoute автоматически останавливает уже запущенный Zapret (winws/winws2 и службу zapret) перед включением ouCore.exe, чтобы не возникала ошибка 177 WinDivert. При включении тумблера «Автозапуск с Windows» в ouRoute автозапуск старого Zapret также отключается автоматически.",
            RelatedIds: ["errors_reset", "perf_mode", "first_start"]
        ),
        new(
            Id: "errors_reset",
            Title: "Ошибки и «Сброс сети»",
            Keywords: ["ошибк", "сброс", "сети", "не запуска", "завис", "сломал", "краш", "вылет", "dns", "лог", "диагност", "windivert"],
            Answer: "Если соединение зависло или пропал интернет, нажми кнопку «Сброс сети» в «Настройках» (или быструю команду «Перезапуск ядра» в этом чате). Программа остановит процессы ouCore/ouTunnel/TG Proxy, выгрузит WinDivert, откатит системный PAC и выполнит ipconfig /flushdns.",
            RelatedIds: ["zapret_conflict", "deep_check", "perf_mode"]
        ),
        new(
            Id: "custom_lists",
            Title: "Свои сайты и сервисы",
            Keywords: ["свои", "список", "списк", "домен", "сервис", "ссылк", "добав", "ipset", "банк", "исключ", "игр", "steam"],
            Answer: "На вкладке «Сервисы» можно посмотреть поддерживаемые ресурсы и добавить свои домены прямо в нужную категорию. В «Настройках» есть редактор списков «DPI-домены», «Proxy-домены» и «IP / подсети» — они сохраняются отдельно и не перезаписываются при обновлении с GitHub.",
            RelatedIds: ["modes", "first_start", "themes_updates"]
        ),
        new(
            Id: "themes_updates",
            Title: "Темы, обновления и помощник",
            Keywords: ["тем", "палитр", "цвет", "обнов", "верс", "скролл", "маскот", "помощн", "скрыть", "убрать", "удал", "настройк"],
            Answer: "В «Настройках» доступны 6 цветовых палитр (Системный, Лаванда, Шалфей, Океан, Терракота, Монохром), переключатель «Показывать помощника» и кнопка удаления ouRoute. Новые версии отображаются плашкой в шапке окна — обновление ставится поверх без потери настроек и подписки.",
            RelatedIds: ["perf_mode", "first_start", "pro"]
        )
    ];

    public static IReadOnlyList<MascotTopic> GetStarterTopics() =>
    [
        GetById("first_start")!,
        GetById("telegram")!,
        GetById("deep_check")!,
        GetById("zapret_conflict")!
    ];

    public static MascotTopic? GetById(string id) =>
        Topics.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<MascotTopic> GetRelatedTopics(MascotTopic topic)
    {
        var list = new List<MascotTopic>(3);
        foreach (string relId in topic.RelatedIds)
        {
            var found = GetById(relId);
            if (found is not null)
                list.Add(found);
        }
        return list;
    }

    public static (string Answer, IReadOnlyList<MascotTopic> Related) FindBestAnswer(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return (
                "Спроси меня про профили DPI, TG Proxy, ошибки WinDivert, режим производительности или нажми кнопку на вкладке «Команды»!",
                GetStarterTopics().Take(3).ToArray()
            );
        }

        string norm = query.Trim().ToLowerInvariant();
        var tokens = norm.Split([' ', ',', '.', '!', '?', ':', ';', '-', '(', ')', '/'], StringSplitOptions.RemoveEmptyEntries);

        MascotTopic? best = null;
        int bestScore = 0;

        foreach (var topic in Topics)
        {
            int score = 0;
            string titleLower = topic.Title.ToLowerInvariant();

            if (titleLower.Contains(norm, StringComparison.Ordinal))
                score += 12;

            foreach (string kw in topic.Keywords)
            {
                if (norm.Contains(kw, StringComparison.Ordinal))
                    score += kw.Length >= 5 ? 6 : 4;
                else
                {
                    foreach (string tok in tokens)
                    {
                        if (tok.Length >= 3 && (kw.StartsWith(tok, StringComparison.Ordinal) || tok.StartsWith(kw, StringComparison.Ordinal)))
                            score += 3;
                    }
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = topic;
            }
        }

        if (best is not null && bestScore > 0)
            return (best.Answer, GetRelatedTopics(best));

        return (
            "Не совсем поняла вопрос, но я хорошо разбираюсь в ouRoute! Выбери одну из похожих тем ниже или загляни во вкладку «Команды».",
            [GetById("first_start")!, GetById("auto_select")!, GetById("errors_reset")!]
        );
    }
}
