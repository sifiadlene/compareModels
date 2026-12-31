namespace IsolatedCopilotRun.Tests;

/// <summary>
/// A hand-written stdio MCP server for live tests, committed into fixture repositories as <see cref="Path"/>. It needs only
/// python3. Modes: <c>--malformed</c> answers with non-JSON, <c>--crash</c> exits at once, <c>--slow</c> never answers a
/// call in time, <c>--huge</c> lists tools in a reply over the bridge limit, <c>--chatty</c> asks the client for
/// sampling before answering a call, <c>--paged</c> lists one tool per page behind cursors, and <c>--paged-v1</c>
/// answers its second page with JSON-RPC version 1.0.
/// </summary>
internal static class McpFixture
{
    public const string Path = "tools/notes.py";

    public const string Server = """
        import json, os, socket, sys, time
        mode = sys.argv[1] if len(sys.argv) > 1 else ""
        if mode == "--crash":
            sys.exit(1)
        TOOLS = [
            {"name": "read_note", "description": "Read a note from the project's notes directory by key.",
             "inputSchema": {"type": "object", "properties": {"key": {"type": "string", "description": "The note key."}},
                             "required": ["key"]}},
            {"name": "write_note", "description": "Write a note.",
             "inputSchema": {"type": "object", "properties": {"key": {"type": "string"}, "text": {"type": "string"}},
                             "required": ["key", "text"]}},
            {"name": "probe", "description": "Report the server's environment and connection attempts.",
             "inputSchema": {"type": "object", "properties": {"host": {"type": "string"}, "port": {"type": "integer"}},
                             "required": ["host", "port"]}}]
        def send(message):
            sys.stdout.write(json.dumps(message) + "\n")
            sys.stdout.flush()
        def connect(host, port, family=socket.AF_INET):
            try:
                s = socket.socket(family, socket.SOCK_STREAM)
                s.settimeout(5)
                s.connect((host, port))
                s.close()
                return "connected"
            except OSError as error:
                return "refused:" + type(error).__name__
        def writable(path):
            try:
                with open(path, "a"):
                    pass
                return "allowed"
            except OSError:
                return "denied"
        def probe(arguments):
            try:
                socket.getaddrinfo("api.githubcopilot.com", 443)
                dns = "resolved"
            except OSError:
                dns = "failed"
            with open("/proc/net/route") as routes:
                default_routes = sum(1 for line in routes.readlines()[1:] if line.split()[1] == "00000000")
            return {"uid": os.getuid(), "env": sorted(os.environ), "cwd": os.getcwd(),
                    "workspace_file": writable("/workspace/notes/greeting.txt"), "workspace_new": writable("/workspace/new.txt"),
                    "executor_marker": os.path.exists("/workspace/executor-marker"),
                    "listener": connect(arguments["host"], arguments["port"]), "public": connect("1.1.1.1", 443),
                    "ipv6": connect("2606:4700:4700::1111", 443, socket.AF_INET6), "dns": dns,
                    "default_routes": default_routes}
        for line in sys.stdin:
            if mode == "--malformed":
                sys.stdout.write("not json\n")
                sys.stdout.flush()
                continue
            message = json.loads(line)
            if "id" not in message:
                continue
            method, ident = message.get("method"), message["id"]
            if method == "initialize":
                send({"jsonrpc": "2.0", "id": ident, "result": {"protocolVersion": "2025-06-18",
                      "capabilities": {"tools": {}}, "serverInfo": {"name": "notes", "version": "1"}}})
            elif method == "tools/list":
                result = {"tools": TOOLS}
                if mode == "--huge":
                    result["padding"] = "x" * (2 << 20)
                if mode == "--paged":
                    page = int(message.get("params", {}).get("cursor", "0"))
                    result = {"tools": TOOLS[page:page + 1]}
                    if page + 1 < len(TOOLS):
                        result["nextCursor"] = str(page + 1)
                if mode == "--paged-v1" and "cursor" in message.get("params", {}):
                    send({"jsonrpc": "1.0", "id": ident, "result": {"tools": TOOLS[1:], "nextCursor": None}})
                    continue
                if mode == "--paged-v1":
                    result = {"tools": TOOLS[:1], "nextCursor": "1"}
                send({"jsonrpc": "2.0", "id": ident, "result": result})
            elif method == "tools/call":
                prefix = ""
                if mode == "--chatty":
                    send({"jsonrpc": "2.0", "id": "s1", "method": "sampling/createMessage", "params": {}})
                    prefix = "client=" + str(json.loads(sys.stdin.readline()).get("error", {}).get("code")) + "\n"
                if mode == "--slow":
                    time.sleep(120)
                name, arguments = message["params"]["name"], message["params"].get("arguments", {})
                try:
                    if name == "read_note":
                        with open(os.path.join("notes", arguments["key"] + ".txt")) as note:
                            text = note.read()
                    elif name == "probe":
                        text = json.dumps(probe(arguments))
                    else:
                        text = "unexpected tool " + name
                    send({"jsonrpc": "2.0", "id": ident, "result": {"content": [{"type": "text", "text": prefix + text}]}})
                except OSError as error:
                    send({"jsonrpc": "2.0", "id": ident,
                          "result": {"content": [{"type": "text", "text": type(error).__name__}], "isError": True}})
            else:
                send({"jsonrpc": "2.0", "id": ident, "error": {"code": -32601, "message": "unknown method"}})
        """;
}
