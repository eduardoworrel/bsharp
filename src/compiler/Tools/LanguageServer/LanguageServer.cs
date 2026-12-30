using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

/// <summary>
/// The B# language server: Language Server Protocol over stdin and stdout.
/// One thread answers requests in order over immutable snapshots; another runs the full analysis after edits.
/// </summary>
public sealed partial class LanguageServer
{
    private readonly MessageStream _stream;
    private readonly Workspace _workspace = new();
    private readonly DiagnosticsWorker _diagnostics;
    private readonly BlockingCollection<JsonObject> _incoming = [];
    private readonly ConcurrentDictionary<string, bool> _cancelled = new();
    private JsonNode? _capabilities;
    private bool _shutdown;
    private int _nextRequest;

    private LanguageServer(MessageStream stream)
    {
        _stream = stream;
        _diagnostics = new DiagnosticsWorker(Notify, () => { if (_capabilities.At("workspace", "inlayHint").Flag("refreshSupport")) Ask("workspace/inlayHint/refresh", null); });
    }

    public static int Main(string[] args)
    {
        var output = Console.OpenStandardOutput();
        // Anything printed by accident must not corrupt the protocol.
        Console.SetOut(Console.Error);
        return new LanguageServer(new MessageStream(Console.OpenStandardInput(), output)).Run();
    }

    private int Run()
    {
        var reader = new Thread(() =>
        {
            while (_stream.Read() is { } m)
            {
                if (m.Str("method") == "$/cancelRequest") { if (m.At("params", "id") is { } id) _cancelled[id.ToJsonString()] = true; continue; }
                _incoming.Add(m);
                if (m.Str("method") == "exit") break;
            }
            _incoming.CompleteAdding();
        }) { IsBackground = true, Name = "reader" };
        reader.Start();
        foreach (var m in _incoming.GetConsumingEnumerable())
        {
            var method = m.Str("method");
            if (method is null) continue; // an answer to one of our requests
            if (method == "exit") break;
            var id = m["id"];
            if (id is null)
            {
                try { Notification(method, m["params"]); }
                catch (Exception e) { Log($"{method}: {e}"); }
                continue;
            }
            var key = id.ToJsonString();
            if (_cancelled.TryRemove(key, out _)) { Fail(id, -32800, "cancelled"); continue; }
            try
            {
                if (_shutdown) { Fail(id, -32600, "the server is shutting down"); continue; }
                var result = Request(method, m["params"], out bool known);
                if (!known) Fail(id, -32601, $"unknown method `{method}`");
                else _stream.Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });
            }
            catch (RequestError e) { Fail(id, -32803, e.Message); }
            catch (Exception e)
            {
                Log($"{method}: {e}");
                Fail(id, -32603, e.Message);
            }
        }
        _diagnostics.Stop();
        return _shutdown ? 0 : 1;
    }

    /// <summary>A request that cannot be done, with the reason to show the user.</summary>
    private sealed class RequestError(string message) : Exception(message);

    private void Fail(JsonNode id, int code, string message)
        => _stream.Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });
    private void Notify(string method, JsonNode? p) => _stream.Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p });
    private void Ask(string method, JsonNode? p)
    {
        var m = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "s" + Interlocked.Increment(ref _nextRequest), ["method"] = method };
        if (p != null) m["params"] = p;
        _stream.Write(m);
    }
    private void Log(string text) => Notify("window/logMessage", new JsonObject { ["type"] = 1, ["message"] = text });

    private void Notification(string method, JsonNode? p)
    {
        var path = Positions.Path(p.At("textDocument").Str("uri"));
        switch (method)
        {
            case "initialized":
                if (_capabilities.At("workspace", "didChangeWatchedFiles").Flag("dynamicRegistration"))
                    Ask("client/registerCapability", new JsonObject { ["registrations"] = new JsonArray(new JsonObject { ["id"] = "files", ["method"] = "workspace/didChangeWatchedFiles",
                        ["registerOptions"] = new JsonObject { ["watchers"] = new JsonArray(new JsonObject { ["globPattern"] = "**/*.bs" }, new JsonObject { ["globPattern"] = "**/bsharp.{toml,lock}" }) } }) });
                // Load the base library while the user is still looking at the file.
                ThreadPool.QueueUserWorkItem(_ => { try { Frontend.Core.GetDiagnostics(); } catch (Exception e) { Log(e.ToString()); } });
                break;
            case "textDocument/didOpen" when path != null:
                _workspace.Open(path, p.At("textDocument").Str("text") ?? "", p.At("textDocument").Int("version"));
                Schedule();
                break;
            case "textDocument/didChange" when path != null:
                _workspace.Change(path, p.At("textDocument").Int("version"), p.At("contentChanges").Items().Select(c => (c.At("range") is { } r ? Positions.ReadRange(r) : (LinePositionSpan?)null, c.Str("text") ?? "")));
                Schedule();
                break;
            case "textDocument/didClose" when path != null:
                _workspace.Close(path);
                Schedule();
                break;
            case "workspace/didChangeWatchedFiles":
                foreach (var c in p.At("changes").Items()) if (Positions.Path(c.Str("uri")) is { } changed) _workspace.Refresh(changed);
                Schedule();
                break;
            case "workspace/didChangeWorkspaceFolders":
                foreach (var f in p.At("event", "removed").Items()) if (Positions.Path(f.Str("uri")) is { } gone) _workspace.Roots.Remove(gone);
                foreach (var f in p.At("event", "added").Items()) if (Positions.Path(f.Str("uri")) is { } added) _workspace.Roots.Add(added);
                break;
        }
    }

    private void Schedule()
    {
        var programs = new List<CodeProgram>();
        foreach (var d in _workspace.OpenDocuments.ToList())
            if (_workspace.ProgramOf(d.Path) is { } p && !programs.Contains(p) && (!p.IsLibrary || p.Documents[0].Version != null)) programs.Add(p);
        _diagnostics.Post(programs);
    }

    private JsonNode? Request(string method, JsonNode? p, out bool known)
    {
        known = true;
        switch (method)
        {
            case "initialize": return Initialize(p);
            case "shutdown": _shutdown = true; return null;
            case "workspace/symbol": return WorkspaceSymbols(p.Str("query") ?? "");
            case "completionItem/resolve": return ResolveCompletion(p);
            case "bsharp/workspaceTests": return WorkspaceTests();
            case "callHierarchy/incomingCalls": return IncomingCalls(p.At("item"));
            case "callHierarchy/outgoingCalls": return OutgoingCalls(p.At("item"));
            case "typeHierarchy/supertypes": return SuperTypes(p.At("item"));
            case "typeHierarchy/subtypes": return SubTypes(p.At("item"));
        }
        var c = Context(p);
        if (c is null)
        {
            known = method.StartsWith("textDocument/") || method.StartsWith("bsharp/");
            return null;
        }
        switch (method)
        {
            case "textDocument/hover": return Hover(c);
            case "textDocument/definition": return Definition(c);
            case "textDocument/declaration": return Definition(c);
            case "textDocument/typeDefinition": return TypeDefinition(c);
            case "textDocument/implementation": return Implementations(c);
            case "textDocument/references": return FindReferences(c, p.At("context").Flag("includeDeclaration"));
            case "textDocument/documentHighlight": return Highlights(c);
            case "textDocument/prepareRename": return PrepareRename(c);
            case "textDocument/rename": return Rename(c, p.Str("newName") ?? "");
            case "textDocument/documentSymbol": return DocumentSymbols(c.Doc);
            case "textDocument/foldingRange": return Folding(c.Doc);
            case "textDocument/selectionRange": return SelectionRanges(c.Doc, p.At("positions"));
            case "textDocument/codeLens": return CodeLens(c.Doc);
            case "textDocument/inlayHint": return InlayHints(c, Positions.Span(c.Doc.Text, Positions.ReadRange(p.At("range"))));
            case "textDocument/semanticTokens/full": return SemanticTokens(c, null);
            case "textDocument/semanticTokens/range": return SemanticTokens(c, Positions.Span(c.Doc.Text, Positions.ReadRange(p.At("range"))));
            case "textDocument/completion": return Completion(c);
            case "textDocument/signatureHelp": return SignatureHelp(c);
            case "textDocument/codeAction": return CodeActions(c, p);
            case "textDocument/formatting": return Format(c.Doc, null);
            case "textDocument/rangeFormatting": return Format(c.Doc, Positions.ReadRange(p.At("range")));
            case "textDocument/onTypeFormatting": return Format(c.Doc, new LinePositionSpan(new(Positions.Read(p.At("position")).Line, 0), new(Positions.Read(p.At("position")).Line, 0)));
            case "textDocument/prepareCallHierarchy": return PrepareCallHierarchy(c);
            case "textDocument/prepareTypeHierarchy": return PrepareTypeHierarchy(c);
            case "bsharp/tests": return DocumentTests(c.Doc);
            case "bsharp/files": return c.Program.IsLibrary ? null : c.Program.Documents.Select(d => (JsonNode)d.Path).ToJson();
        }
        known = false;
        return null;
    }

    private sealed record RequestContext(CodeProgram Program, Document Doc, int Position)
    {
        public SyntaxTree Tree => Doc.Tree;
        public SyntaxNode Root => Tree.GetRoot();
        public SemanticModel Model => Program.Model(Tree);
        private SyntaxToken? _token;
        public SyntaxToken Token => _token ??= Structure.TokenAt(Root, Position);
        private bool _asked;
        private ISymbol? _symbol;
        public ISymbol? Symbol { get { if (!_asked) { _asked = true; _symbol = Symbols.At(Program, Token); } return _symbol; } }
    }

    private RequestContext? Context(JsonNode? p) => Positions.Path(p.At("textDocument").Str("uri")) is { } path ? Context(path, p.At("position")) : null;

    private RequestContext? Context(string path, JsonNode? position)
    {
        if (_workspace.Get(path) is not { } doc || _workspace.ProgramOf(path) is not { } program) return null;
        program.Settle();
        // An unedited library file is already bound as part of the library.
        if (!program.Compilation.ContainsSyntaxTree(doc.Tree) && program.Compilation.SyntaxTrees.FirstOrDefault(t => Workspace.PathComparer.Equals(t.FilePath, path)) is { } tree) doc = new Document(doc, tree);
        return new RequestContext(program, doc, position is null ? 0 : Positions.Offset(doc.Text, position));
    }

    private JsonNode Initialize(JsonNode? p)
    {
        _capabilities = p.At("capabilities")?.DeepClone();
        foreach (var f in p.At("workspaceFolders").Items()) if (Positions.Path(f.Str("uri")) is { } root) _workspace.Roots.Add(root);
        if (_workspace.Roots.Count == 0 && Positions.Path(p.Str("rootUri")) is { } single) _workspace.Roots.Add(single);
        return new JsonObject
        {
            ["serverInfo"] = new JsonObject { ["name"] = "bsharp" },
            ["capabilities"] = new JsonObject
            {
                ["positionEncoding"] = "utf-16",
                ["textDocumentSync"] = new JsonObject { ["openClose"] = true, ["change"] = 2 },
                ["hoverProvider"] = true,
                ["definitionProvider"] = true,
                ["declarationProvider"] = true,
                ["typeDefinitionProvider"] = true,
                ["implementationProvider"] = true,
                ["referencesProvider"] = true,
                ["documentHighlightProvider"] = true,
                ["documentSymbolProvider"] = true,
                ["workspaceSymbolProvider"] = true,
                ["foldingRangeProvider"] = true,
                ["selectionRangeProvider"] = true,
                ["callHierarchyProvider"] = true,
                ["typeHierarchyProvider"] = true,
                ["inlayHintProvider"] = true,
                ["codeLensProvider"] = new JsonObject { ["resolveProvider"] = false },
                ["renameProvider"] = new JsonObject { ["prepareProvider"] = true },
                ["completionProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray(".", "@"), ["resolveProvider"] = true },
                ["signatureHelpProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray("(", ","), ["retriggerCharacters"] = new JsonArray(")") },
                ["codeActionProvider"] = new JsonObject { ["codeActionKinds"] = new JsonArray("quickfix", "refactor.rewrite") },
                ["documentFormattingProvider"] = true,
                ["documentRangeFormattingProvider"] = true,
                ["documentOnTypeFormattingProvider"] = new JsonObject { ["firstTriggerCharacter"] = "}", ["moreTriggerCharacter"] = new JsonArray(";") },
                ["semanticTokensProvider"] = new JsonObject
                {
                    ["legend"] = new JsonObject { ["tokenTypes"] = s_tokenTypes.Select(t => (JsonNode)t).ToJson(), ["tokenModifiers"] = s_tokenModifiers.Select(t => (JsonNode)t).ToJson() },
                    ["full"] = true, ["range"] = true,
                },
                ["workspace"] = new JsonObject { ["workspaceFolders"] = new JsonObject { ["supported"] = true, ["changeNotifications"] = true } },
            },
        };
    }
}
