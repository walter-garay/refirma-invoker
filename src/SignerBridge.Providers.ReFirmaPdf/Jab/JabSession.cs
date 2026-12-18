using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SignerBridge.Core.Models;

namespace SignerBridge.Providers.ReFirmaPdf.Jab;

internal readonly record struct JavaWindow(IntPtr Hwnd, string Title, string ClassName, uint Pid, int VmId, IntPtr RootAc);

internal readonly record struct NativeWindowInfo(IntPtr Hwnd, string Title, string ClassName, uint Pid);

internal readonly record struct JabNode(int VmId, IntPtr Ac, JabNative.AccessibleContextInfo Info, int Depth);

internal sealed partial class JabSession
{
    private static readonly HashSet<string> NoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "FIR", "AUT", "HARD", "SOFT", "DNI", "DNIE", "RUC", "CN", "SN", "PNOPE", "NTRPE",
        "DE", "DEL", "LA", "LAS", "LOS", "EL", "Y"
    };

    private static readonly string[] NativePinTitleMarkers =
    [
        "Seguridad de Windows",
        "Windows Security",
        "Tarjeta inteligente",
        "Smart Card",
        "Bit4id",
        "SafeNet",
        "eToken",
        "Token",
        "Verificar PIN",
        "Verify PIN",
        "Ingresar PIN",
        "Enter PIN",
        "User PIN"
    ];

    private readonly JabStaDispatcher _sta;

    public JabSession(JabStaDispatcher sta)
    {
        _sta = sta;
    }

    public Task<JavaWindow?> FindJavaWindowAsync(Func<string, bool> titlePredicate, CancellationToken ct)
        => FindJavaWindowAsync((title, _) => titlePredicate(title), ct);

    public Task<JavaWindow?> FindJavaWindowAsync(Func<string, string, bool> predicate, CancellationToken ct)
    {
        return _sta.InvokeAsync(() => FindJavaWindowCore(predicate), ct);
    }

    public Task<List<JavaWindow>> FindAllJavaWindowsAsync(Func<string, string, bool> predicate, CancellationToken ct)
    {
        return _sta.InvokeAsync(() => FindAllJavaWindowsCore(predicate), ct);
    }

    public Task<bool> HasVisibleJavaWindowAsync(Func<string, string, bool> predicate, CancellationToken ct)
    {
        return _sta.InvokeAsync(() =>
            Win32.ListVisibleWindows().Any(w =>
                w.ClassName.Contains("SunAwt", StringComparison.Ordinal) &&
                predicate(w.Title, w.ClassName)), ct);
    }

    public Task<JavaWindow?> WaitForJavaWindowAsync(
        Func<string, bool> titlePredicate,
        TimeSpan timeout,
        CancellationToken ct)
        => WaitForJavaWindowAsync((title, _) => titlePredicate(title), timeout, ct);

    public async Task<JavaWindow?> WaitForJavaWindowAsync(
        Func<string, string, bool> predicate,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var win = await FindJavaWindowAsync(predicate, ct).ConfigureAwait(false);
            if (win is not null)
                return win;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return null;
    }

    public async Task<bool> WaitForWindowToDisappearAsync(
        Func<string, bool> titlePredicate,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var win = await _sta.InvokeAsync(() =>
                Win32.ListVisibleWindows().Any(w => w.ClassName.Contains("SunAwt", StringComparison.Ordinal) && titlePredicate(w.Title)), ct)
                .ConfigureAwait(false);
            if (!win)
                return true;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return false;
    }

    public async Task<bool> WaitForWindowClosedAsync(IntPtr hwnd, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            bool stillVisible = await _sta.InvokeAsync(() =>
                Win32.IsWindow(hwnd) && Win32.IsWindowVisible(hwnd), ct).ConfigureAwait(false);
            if (!stillVisible)
                return true;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        return false;
    }

    public Task<NativeWindowInfo?> FindNativePinWindowAsync(CancellationToken ct)
    {
        return _sta.InvokeAsync(() =>
        {
            foreach (var w in Win32.ListVisibleWindows())
            {
                if (w.ClassName.Contains("SunAwt", StringComparison.Ordinal))
                    continue;
                if (string.IsNullOrWhiteSpace(w.Title))
                    continue;
                if (w.Title.Contains("SignerBridge", StringComparison.OrdinalIgnoreCase) ||
                    w.Title.Contains("ReFirmaInvoker", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isSecurityDialog =
                    w.ClassName.Equals("Credential Dialog Xaml Host", StringComparison.OrdinalIgnoreCase) ||
                    NativePinTitleMarkers.Any(m => w.Title.Contains(m, StringComparison.OrdinalIgnoreCase));

                if (isSecurityDialog)
                    return (NativeWindowInfo?)new NativeWindowInfo(w.Hwnd, w.Title, w.ClassName, w.Pid);
            }
            return null;
        }, ct);
    }

    public Task<JabNode?> FindNodeAsync(JavaWindow win, Func<JabNode, bool> predicate, CancellationToken ct)
    {
        return _sta.InvokeAsync(() => FindNodeCore(win.VmId, win.RootAc, predicate), ct);
    }

    public Task<List<JabNode>> FindAllNodesAsync(JavaWindow win, Func<JabNode, bool> predicate, CancellationToken ct)
    {
        return _sta.InvokeAsync(() => FindAllNodesCore(win.VmId, win.RootAc, predicate), ct);
    }

    public Task<List<JabNode>> FindChildNodesAsync(JabNode parent, Func<JabNode, bool> predicate, CancellationToken ct)
    {
        return _sta.InvokeAsync(() => FindAllNodesCore(parent.VmId, parent.Ac, predicate, skipRoot: true), ct);
    }

    /// <summary>
    /// Searches for a node in the primary window first, then in any visible heavyweight
    /// Swing popup (SunAwtWindow) belonging to the same process.
    /// </summary>
    public Task<JabNode?> FindNodeIncludingPopupsAsync(JavaWindow primaryWin, Func<JabNode, bool> predicate, CancellationToken ct)
    {
        return _sta.InvokeAsync(() =>
        {
            var found = FindNodeCore(primaryWin.VmId, primaryWin.RootAc, predicate);
            if (found is not null)
                return found;

            foreach (var w in Win32.ListVisibleWindows())
            {
                if (w.Pid != primaryWin.Pid || w.Hwnd == primaryWin.Hwnd)
                    continue;
                if (!w.ClassName.Contains("SunAwt", StringComparison.Ordinal))
                    continue;
                if (JabNative.getAccessibleContextFromHWND(w.Hwnd, out int vmId, out IntPtr ac) && ac != IntPtr.Zero)
                {
                    try
                    {
                        found = FindNodeCore(vmId, ac, predicate);
                        if (found is not null)
                            return found;
                    }
                    finally
                    {
                        JabNative.releaseJavaObject(vmId, ac);
                    }
                }
            }
            return null;
        }, ct);
    }

    public Task<List<JabNode>> FindAllNodesIncludingPopupsAsync(JavaWindow primaryWin, Func<JabNode, bool> predicate, CancellationToken ct)
    {
        return _sta.InvokeAsync(() =>
        {
            var results = FindAllNodesCore(primaryWin.VmId, primaryWin.RootAc, predicate);
            if (results.Count > 0)
                return results;

            foreach (var w in Win32.ListVisibleWindows())
            {
                if (w.Pid != primaryWin.Pid || w.Hwnd == primaryWin.Hwnd)
                    continue;
                if (!w.ClassName.Contains("SunAwt", StringComparison.Ordinal))
                    continue;
                if (JabNative.getAccessibleContextFromHWND(w.Hwnd, out int vmId, out IntPtr ac) && ac != IntPtr.Zero)
                {
                    try
                    {
                        var popupResults = FindAllNodesCore(vmId, ac, predicate);
                        if (popupResults.Count > 0)
                            return popupResults;
                    }
                    finally
                    {
                        JabNative.releaseJavaObject(vmId, ac);
                    }
                }
            }
            return results;
        }, ct);
    }

    public Task BringToForegroundAsync(IntPtr hwnd, CancellationToken ct)
    {
        return _sta.InvokeAsync(() =>
        {
            if (Win32.IsIconic(hwnd))
                Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
            Win32.SetForegroundWindow(hwnd);
        }, ct);
    }

    public Task<bool> DoAccessibleActionAsync(JabNode node, string? preferredAction = null, CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() =>
        {
            if (!node.Info.accessibleAction ||
                !JabNative.getAccessibleActions(node.VmId, node.Ac, out var acts) ||
                acts.actionsCount <= 0)
            {
                return false;
            }

            string actionName = acts.actionInfo[0].name;
            if (!string.IsNullOrEmpty(preferredAction))
            {
                for (int i = 0; i < acts.actionsCount; i++)
                {
                    if (acts.actionInfo[i].name.Equals(preferredAction, StringComparison.OrdinalIgnoreCase))
                    {
                        actionName = acts.actionInfo[i].name;
                        break;
                    }
                }
            }

            var todo = new JabNative.AccessibleActionsToDo
            {
                actionsCount = 1,
                actions = new JabNative.AccessibleActionInfo[JabNative.MAX_ACTIONS_TO_DO]
            };
            todo.actions[0] = new JabNative.AccessibleActionInfo { name = actionName };
            return JabNative.doAccessibleActions(node.VmId, node.Ac, ref todo, out _);
        }, ct);
    }

    public Task ClickNodeCenterAsync(JabNode node, CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() =>
        {
            int cx = node.Info.x + node.Info.width / 2;
            int cy = node.Info.y + node.Info.height / 2;
            Win32.ClickAt(cx, cy);
        }, ct);
    }

    public Task<bool> RequestFocusAsync(JabNode node, CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() => JabNative.requestFocus(node.VmId, node.Ac), ct);
    }

    public Task<bool> SetTextContentsAsync(JabNode node, string text, CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() => JabNative.setTextContents(node.VmId, node.Ac, text), ct);
    }

    public Task SendKeysToFocusedAsync(string keys, CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() => System.Windows.Forms.SendKeys.SendWait(keys), ct);
    }

    public Task SendUnicodeTextAsync(string text, int delayMs = 35, CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() => Win32.SendUnicodeString(text, delayMs), ct);
    }

    public Task<List<uint>> GetReFirmaPidsAsync(CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() =>
            Win32.ListVisibleWindows()
                .Where(w => w.ClassName.Contains("SunAwt", StringComparison.Ordinal) &&
                            w.Title.Contains("ReFirma PDF", StringComparison.OrdinalIgnoreCase))
                .Select(w => w.Pid)
                .Distinct()
                .ToList(), ct);
    }

    public Task<string> GetNodeTextAsync(JabNode node, CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() =>
        {
            if (!node.Info.accessibleText) return string.Empty;
            if (!JabNative.getAccessibleTextInfo(node.VmId, node.Ac, out var ti, 0, 0) || ti.charCount <= 0)
                return string.Empty;
            int end = Math.Min(ti.charCount - 1, 512);
            var buf = new StringBuilder(end + 4);
            return JabNative.getAccessibleTextRange(node.VmId, node.Ac, 0, end, buf, (short)(end + 2))
                ? buf.ToString()
                : string.Empty;
        }, ct);
    }

    public Task ReleaseWindowAsync(JavaWindow win, CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() => JabNative.releaseJavaObject(win.VmId, win.RootAc), ct);
    }

    /// <summary>
    /// Evaluates whether a ReFirma certificate display label matches the requested selector,
    /// supporting flexible Peruvian certificate formats (word order, commas, accents, DNI with/without FIR, SN).
    /// </summary>
    public static bool MatchesCertificate(string certDisplayText, CertificateSelector selector)
        => ScoreCertificateMatch(certDisplayText, selector) > 0;

    /// <summary>
    /// Returns a positive score when <paramref name="certDisplayText"/> matches <paramref name="selector"/>,
    /// or 0 when it does not match. Higher scores prefer signing (FIR/non-AUT) certificates and exact matches.
    /// </summary>
    public static int ScoreCertificateMatch(string certDisplayText, CertificateSelector selector)
    {
        if (string.IsNullOrWhiteSpace(certDisplayText))
            return 0;

        string subjectPart = StripSerialSuffix(certDisplayText);
        string certNormFull = NormalizeForMatch(certDisplayText);
        string certNormSubject = NormalizeForMatch(subjectPart);
        var certSubjectTokens = SplitTokens(certNormSubject);

        bool isAuthOnlyCert = certSubjectTokens.Contains("AUT") && !certSubjectTokens.Contains("FIR");
        bool isExplicitSigningCert = certSubjectTokens.Contains("FIR");

        if (string.IsNullOrWhiteSpace(selector.Query))
        {
            // Default selection: prefer FIR/non-AUT signing certificates over AUT certificates
            return isAuthOnlyCert ? 10 : (isExplicitSigningCert ? 60 : 50);
        }

        string rawQuery = selector.Query.Trim();
        string mode = (selector.MatchBy ?? "AUTO").Trim().ToUpperInvariant();

        int baseScore = mode switch
        {
            "FIR" => ScoreFirOrDniMatch(certDisplayText, certNormSubject, certSubjectTokens, rawQuery),
            "SN" => ScoreSerialMatch(certDisplayText, rawQuery),
            "FULL_NAME" => ScoreNameMatch(certNormSubject, certSubjectTokens, rawQuery),
            _ => ScoreAutoMatch(certDisplayText, certNormFull, certNormSubject, certSubjectTokens, rawQuery)
        };

        if (baseScore <= 0)
            return 0;

        if (isExplicitSigningCert)
            baseScore += 25;
        else if (isAuthOnlyCert && !rawQuery.Contains("AUT", StringComparison.OrdinalIgnoreCase))
            baseScore = Math.Max(1, baseScore - 60);

        return baseScore;
    }

    internal static JabNode? SelectBestCertificate(IEnumerable<JabNode> candidates, CertificateSelector selector)
    {
        JabNode? best = null;
        int bestScore = 0;

        foreach (var candidate in candidates)
        {
            int score = ScoreCertificateMatch(candidate.Info.name, selector);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return best;
    }

    private static int ScoreAutoMatch(
        string certDisplayText,
        string certNormFull,
        string certNormSubject,
        List<string> certSubjectTokens,
        string rawQuery)
    {
        int best = 0;

        int snScore = ScoreSerialMatch(certDisplayText, rawQuery);
        if (snScore > best) best = snScore;

        int firScore = ScoreFirOrDniMatch(certDisplayText, certNormSubject, certSubjectTokens, rawQuery);
        if (firScore > best) best = firScore;

        int nameScore = ScoreNameMatch(certNormSubject, certSubjectTokens, rawQuery);
        if (nameScore > best) best = nameScore;

        if (best == 0)
        {
            string queryNorm = NormalizeForMatch(rawQuery);
            if (!string.IsNullOrEmpty(queryNorm) && certNormFull.Contains(queryNorm, StringComparison.Ordinal))
                best = 70;
        }

        return best;
    }

    private static int ScoreFirOrDniMatch(
        string certDisplayText,
        string certNormSubject,
        List<string> certSubjectTokens,
        string rawQuery)
    {
        string normalizedQuery = NormalizeForMatch(rawQuery);
        if (string.IsNullOrEmpty(normalizedQuery))
            return 0;

        // Extract core identifier (e.g. "FIR 09428893", "DNI:09428893", "PNOPE-09428893", "09428893" -> "09428893")
        string cleanedId = StripDniPrefixes(normalizedQuery);
        if (string.IsNullOrEmpty(cleanedId))
            return 0;

        // 1. Exact "FIR <id>" in subject (highest confidence for RENIEC DNIe / ECEP)
        if (certNormSubject.Contains($"FIR {cleanedId}", StringComparison.Ordinal) ||
            certDisplayText.Contains($"FIR {cleanedId}", StringComparison.OrdinalIgnoreCase))
        {
            return 140;
        }

        // 2. Exact standalone token match for the DNI/ID inside subject (handles "(09428893)", "- 09428893", "PNOPE-09428893", "DNI:09428893")
        if (certSubjectTokens.Any(t => t.Equals(cleanedId, StringComparison.Ordinal)))
            return 115;

        // 3. Token ending with the DNI/ID when prefixed without separator (e.g. "PNOPE09428893", "DNI09428893")
        if (cleanedId.Length >= 6 &&
            certSubjectTokens.Any(t => t.EndsWith(cleanedId, StringComparison.Ordinal) &&
                                       (t.StartsWith("DNI", StringComparison.Ordinal) ||
                                        t.StartsWith("PNOPE", StringComparison.Ordinal) ||
                                        t.StartsWith("NTRPE", StringComparison.Ordinal) ||
                                        t.StartsWith("FIR", StringComparison.Ordinal) ||
                                        t.StartsWith("RUC", StringComparison.Ordinal))))
        {
            return 105;
        }

        return 0;
    }

    private static int ScoreSerialMatch(string certDisplayText, string rawQuery)
    {
        string queryHex = NormalizeSerial(rawQuery);
        if (queryHex.Length < 4 || !IsHexString(queryHex))
            return 0;

        string queryTrimmed = TrimLeadingZerosHex(queryHex);

        string? certSerial = ExtractSerialHex(certDisplayText);
        if (!string.IsNullOrEmpty(certSerial))
        {
            string certTrimmed = TrimLeadingZerosHex(certSerial);

            if (certSerial.Equals(queryHex, StringComparison.OrdinalIgnoreCase) ||
                (queryTrimmed.Length >= 4 && certTrimmed.Equals(queryTrimmed, StringComparison.OrdinalIgnoreCase)))
                return 150;

            if (certSerial.Contains(queryHex, StringComparison.OrdinalIgnoreCase) ||
                (queryTrimmed.Length >= 4 && certTrimmed.Contains(queryTrimmed, StringComparison.OrdinalIgnoreCase)))
                return 130;
        }

        // Fallback if certificate text didn't use "(SN:...)" wrapper
        string fullSerial = NormalizeSerial(certDisplayText);
        if ((queryHex.Length >= 8 && fullSerial.Contains(queryHex, StringComparison.OrdinalIgnoreCase)) ||
            (queryTrimmed.Length >= 8 && fullSerial.Contains(queryTrimmed, StringComparison.OrdinalIgnoreCase)))
            return 90;

        return 0;
    }

    private static int ScoreNameMatch(string certNormSubject, List<string> certSubjectTokens, string rawQuery)
    {
        string queryNorm = NormalizeForMatch(StripSerialSuffix(rawQuery));
        if (string.IsNullOrEmpty(queryNorm))
            return 0;

        // 1. Direct normalized substring match (handles accents, commas, casing, extra spaces)
        if (certNormSubject.Contains(queryNorm, StringComparison.Ordinal))
            return 125;

        // 2. Order-independent token match (handles "Beatriz Rocio Valdivia Alvarado" vs "VALDIVIA ALVARADO Beatriz Rocio",
        //    "VALDIVIA, BEATRIZ", "Beatriz Valdivia", "PEREZ GOMEZ, JUAN CARLOS", etc.)
        var allQueryTokens = SplitTokens(queryNorm);
        if (allQueryTokens.Count == 0)
            return 0;

        var meaningfulTokens = allQueryTokens.Where(t => !NoiseTokens.Contains(t)).ToList();
        var tokensToMatch = meaningfulTokens.Count > 0 ? meaningfulTokens : allQueryTokens;

        int exactTokenHits = 0;
        foreach (string qToken in tokensToMatch)
        {
            if (certSubjectTokens.Any(c => c.Equals(qToken, StringComparison.Ordinal)))
            {
                exactTokenHits++;
            }
            else if (qToken.Length >= 3 && certSubjectTokens.Any(c => c.StartsWith(qToken, StringComparison.Ordinal)))
            {
                // Prefix match (e.g. "VALD" or abbreviated token)
            }
            else
            {
                return 0; // Every requested name token must be present
            }
        }

        return exactTokenHits == tokensToMatch.Count ? 110 : 95;
    }

    internal static string StripSerialSuffix(string text)
    {
        int snIdx = text.IndexOf("(SN:", StringComparison.OrdinalIgnoreCase);
        return snIdx >= 0 ? text[..snIdx] : text;
    }

    internal static string? ExtractSerialHex(string text)
    {
        var match = SerialSuffixRegex().Match(text);
        return match.Success ? NormalizeSerial(match.Groups[1].Value) : null;
    }

    private static string TrimLeadingZerosHex(string hex)
    {
        string trimmed = hex.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    private static string NormalizeSerial(string s)
    {
        string trimmed = s.Trim();
        if (trimmed.StartsWith("SN:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..];
        else if (trimmed.StartsWith("SN=", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..];

        return trimmed
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    private static bool IsHexString(string s)
    {
        foreach (char c in s)
        {
            bool isHex = (c >= '0' && c <= '9') ||
                         (c >= 'a' && c <= 'f') ||
                         (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return s.Length > 0;
    }

    private static string StripDniPrefixes(string normalizedQuery)
    {
        var tokens = SplitTokens(normalizedQuery);
        var filtered = tokens.Where(t => t is not ("FIR" or "AUT" or "DNI" or "DNIE" or "PNOPE" or "NTRPE" or "RUC" or "CE" or "HARD" or "SOFT")).ToList();
        return filtered.Count > 0 ? string.Join(' ', filtered) : normalizedQuery;
    }

    internal static string NormalizeForMatch(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        bool prevSpace = true;

        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToUpperInvariant(ch));
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    private static List<string> SplitTokens(string normalized)
        => string.IsNullOrWhiteSpace(normalized)
            ? []
            : [.. normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    [GeneratedRegex(@"\(\s*SN\s*:\s*([0-9A-Fa-f:\-\s]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex SerialSuffixRegex();

    private static JavaWindow? FindJavaWindowCore(Func<string, string, bool> predicate)
    {
        foreach (var w in Win32.ListVisibleWindows())
        {
            if (!w.ClassName.Contains("SunAwt", StringComparison.Ordinal))
                continue;
            if (!predicate(w.Title, w.ClassName))
                continue;
            if (JabNative.getAccessibleContextFromHWND(w.Hwnd, out int vmId, out IntPtr ac) && ac != IntPtr.Zero)
                return new JavaWindow(w.Hwnd, w.Title, w.ClassName, w.Pid, vmId, ac);
        }
        return null;
    }

    private static List<JavaWindow> FindAllJavaWindowsCore(Func<string, string, bool> predicate)
    {
        var list = new List<JavaWindow>();
        foreach (var w in Win32.ListVisibleWindows())
        {
            if (!w.ClassName.Contains("SunAwt", StringComparison.Ordinal))
                continue;
            if (!predicate(w.Title, w.ClassName))
                continue;
            if (JabNative.getAccessibleContextFromHWND(w.Hwnd, out int vmId, out IntPtr ac) && ac != IntPtr.Zero)
                list.Add(new JavaWindow(w.Hwnd, w.Title, w.ClassName, w.Pid, vmId, ac));
        }
        return list;
    }

    private static JabNode? FindNodeCore(int vmId, IntPtr rootAc, Func<JabNode, bool> predicate)
    {
        JabNode? found = null;
        void Walk(IntPtr ac, int depth)
        {
            if (found is not null || ac == IntPtr.Zero || depth > 20) return;
            if (!JabNative.getAccessibleContextInfo(vmId, ac, out var info)) return;

            var node = new JabNode(vmId, ac, info, depth);
            if (predicate(node))
            {
                found = node;
                return;
            }

            for (int i = 0; i < info.childrenCount; i++)
            {
                IntPtr child = JabNative.getAccessibleChildFromContext(vmId, ac, i);
                if (child != IntPtr.Zero)
                {
                    Walk(child, depth + 1);
                    if (found is null || found.Value.Ac != child)
                        JabNative.releaseJavaObject(vmId, child);
                }
            }
        }
        Walk(rootAc, 0);
        return found;
    }

    private static List<JabNode> FindAllNodesCore(int vmId, IntPtr rootAc, Func<JabNode, bool> predicate, bool skipRoot = false)
    {
        var list = new List<JabNode>();
        void Walk(IntPtr ac, int depth)
        {
            if (ac == IntPtr.Zero || depth > 20) return;
            if (!JabNative.getAccessibleContextInfo(vmId, ac, out var info)) return;

            var node = new JabNode(vmId, ac, info, depth);
            if ((!skipRoot || depth > 0) && predicate(node))
                list.Add(node);

            for (int i = 0; i < info.childrenCount; i++)
            {
                IntPtr child = JabNative.getAccessibleChildFromContext(vmId, ac, i);
                if (child != IntPtr.Zero)
                {
                    Walk(child, depth + 1);
                    if (list.Count == 0 || list[^1].Ac != child)
                        JabNative.releaseJavaObject(vmId, child);
                }
            }
        }
        Walk(rootAc, 0);
        return list;
    }
}
