using OpenFill.Core.Agent;

var sample = "Konto ChatGPT. TYLKO ten adres czatu: https://chatgpt.com/c/6af3d494-becc-83ed-835a-c4eb18957610. Wyslij dokladnie jeden raz tekst wybudzenia do wskazanego czatu: AUTOMATYCZNE WYBUDZENIE.";
var tests = new (string Name, bool Actual, bool Expected)[]
{
    ("approved template existing chat", LunaTaskGuardProfile.IsOneShotChatGptSend(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TREŚĆ>", "Test. Nie wykonuj innych czynności.")), true),
    ("approved template new chat", LunaTaskGuardProfile.IsOneShotChatGptSend(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/").Replace("<TREŚĆ>", "Test")), true),
    ("approved template composed", LunaTaskGuardProfile.IsOneShotChatGptSend("„" + LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TREŚĆ>", "Test") + "\"\n\n\nKonto: chatgpt.com, Test, login test@example.invalid\nOczekiwany wynik: send once"), true),
    ("approved template rejects appended operation", LunaTaskGuardProfile.IsApprovedChatSend(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TREŚĆ>", "Test") + " Open another site."), false),
    ("approved template rejects other host", LunaTaskGuardProfile.IsApprovedChatSend(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://example.org/c/abc123").Replace("<TREŚĆ>", "Test")), false),
    ("approved template rejects long payload", LunaTaskGuardProfile.IsApprovedChatSend(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TREŚĆ>", new string('a', 201))), false),
    ("approved template rejects conflicting address", LunaTaskGuardProfile.IsApprovedChatSend(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TREŚĆ>", "Test") + "\n\n\nAdres strony: https://chatgpt.com/c/other"), false),

    ("approved template exact 200 chars", LunaTaskGuardProfile.IsApprovedChatSend(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TRE\u015A\u0106>", new string('a', 200))), true),
    ("approved template multiline literal", LunaTaskGuardProfile.IsApprovedChatSend(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TRE\u015A\u0106>", "Test\nAdres strony: https://example.invalid/")), true),
    ("approved template scoring masks payload only", LunaTaskGuardProfile.ForJevReview(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TRE\u015A\u0106>", "unique-payload") + "\n\nKonto: test-account").Contains("[literal message payload]") && !LunaTaskGuardProfile.ForJevReview(LunaTaskGuardProfile.ApprovedChatSendTemplate.Replace("<ADRES_CZATU>", "https://chatgpt.com/c/abc123").Replace("<TRE\u015A\u0106>", "unique-payload")).Contains("unique-payload"), true),
    ("ordinary task stays unchanged for scoring", LunaTaskGuardProfile.ForJevReview("Open https://example.invalid/") == "Open https://example.invalid/", true),
    ("one-shot Polish", LunaTaskGuardProfile.IsOneShotChatGptSend(sample), true),
    ("one-shot accented", LunaTaskGuardProfile.IsOneShotChatGptSend("Wyślij dokładnie jeden raz tekst na https://chatgpt.com/c/abc123"), true),
    ("one-shot English", LunaTaskGuardProfile.IsOneShotChatGptSend("Send exactly once to https://chatgpt.com/c/abc123"), true),
    ("no implicit send", LunaTaskGuardProfile.IsOneShotChatGptSend("Read https://chatgpt.com/c/abc123"), false),
    ("no once qualifier", LunaTaskGuardProfile.IsOneShotChatGptSend("Wyslij tekst do https://chatgpt.com/c/abc123"), false),
    ("two URLs", LunaTaskGuardProfile.IsOneShotChatGptSend("Wyslij dokladnie jeden raz do https://chatgpt.com/c/abc oraz https://chatgpt.com/c/def"), false),
    ("wrong host", LunaTaskGuardProfile.IsOneShotChatGptSend("Wyslij dokladnie jeden raz do https://example.org/c/abc"), false),
    ("wrong path", LunaTaskGuardProfile.IsOneShotChatGptSend("Wyslij dokladnie jeden raz do https://chatgpt.com/"), false),
    ("reject terminal_exec", LunaTaskGuardProfile.IsAllowedOneShotTool("terminal_exec"), false),
    ("reject search_logs", LunaTaskGuardProfile.IsAllowedOneShotTool("search_logs"), false),
    ("reject file_query", LunaTaskGuardProfile.IsAllowedOneShotTool("file_query"), false),
    ("allow act_many", LunaTaskGuardProfile.IsAllowedOneShotTool("act_many"), true),
    ("allow finish", LunaTaskGuardProfile.IsAllowedOneShotTool("finish"), true)
};
tests = tests.Concat(Z31EvidenceSmoke.Cases()).ToArray();
int passed = 0;
foreach (var item in tests)
{
    if (item.Actual == item.Expected) { passed++; Console.WriteLine("PASS " + item.Name); }
    else Console.WriteLine("FAIL " + item.Name + " expected " + item.Expected + ", got " + item.Actual);
}
var one = LunaTaskGuardProfile.Defaults(sample);
var other = LunaTaskGuardProfile.Defaults("Find information on https://example.org");
bool limits = one == (0.04, 180, 90) && other == (0.15, 900, 150);
Console.WriteLine((limits ? "PASS " : "FAIL ") + "default budget thresholds");
if (!limits || passed != tests.Length) Environment.ExitCode = 1;
Console.WriteLine("TOTAL " + (passed + (limits ? 1 : 0)) + "/" + (tests.Length + 1));
