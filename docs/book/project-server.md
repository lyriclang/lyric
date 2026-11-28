# Project: a server

The second project is a small JSON web service: `jsonserver` stores a catalog of items and answers
HTTP requests over `std.http`. `GET /items` returns the list, `GET /items/2` returns one item, and
`POST /items` adds one. Started without arguments, the program binds an ephemeral loopback port,
runs the server in a structured `TaskScope`, queries itself with `Client`, prints the responses, and
shuts down cleanly. Started with a port argument, it stays up for `curl` or a browser until `SIGINT`
or `SIGTERM`.

The complete example lives in [`examples/jsonserver`](../../examples/jsonserver/src/main.lyr).

## The data model

Each item and error payload is a `struct` conforming to `Codable`. Because `std.codec.Codable`
synthesizes JSON encoding and decoding from the type's fields at compile time, there is no
reflection overhead or boilerplate:

```lyric
import std { codec { Codable }, io { println }, json { decode, encode } };

struct Item :: Codable & Equatable {
    id: int,
    name: string,
    price: float,
}

fn main(): void throws Error {
    let bread = Item { id = 1, name = "Brot", price = 2.5 };
    let text = try encode(bread);
    println(text);

    let back = try decode<Item>(text);
    println(back == bread);

    let many = try decode<Item[]>("[{\"id\": 2, \"name\": \"Käse\", \"price\": 7.0}]");
    println(many[0].name);
}
```

```output
{"id":1,"name":"Brot","price":2.5}
true
Käse
```

If incoming JSON has a missing field or a mismatched type, `decode` throws a `DecodeError` naming
the exact JSON path (such as `[0].price`), which the HTTP handler turns into a `400 Bad Request`
instead of crashing the server.

## State and request handling

In Lyric 5, `class` methods can mutate fields through `this` directly without marking every method
`mut`, so an `ItemStore` class encapsulates both the item list and the HTTP handler cleanly:

```lyric
import std {
    codec { Codable },
    collections { List },
    http { Method, Request, Response },
    io { println },
    uri { Uri },
};

struct Item :: Codable & Equatable {
    id: int,
    name: string,
    price: float,
}

struct NewItem :: Codable {
    name: string,
    price: float,
}

struct Problem :: Codable {
    error: string,
}

class ItemStore {
    var items: List<Item> = List<Item>.new(),

    static fn seeded(): ItemStore {
        let store = ItemStore { };
        store.items.push(Item { id = 1, name = "Brot", price = 2.5 });
        return store;
    }

    fn handle(req: Request): Response throws Error {
        import std.json { JsonError };
        import std.codec { DecodeError };

        let path = req.uri.path;
        if (path == "/items" && req.method == Method.Get) {
            return try Response.withJson(this.items.toArray());
        }
        if (path == "/items" && req.method == Method.Post) {
            try {
                let fresh = req.json<NewItem>();
                let item = Item {
                    id = this.items.length() + 1,
                    name = fresh.name,
                    price = fresh.price,
                };
                this.items.push(item);
                let res = try Response.withJson(item, 201);
                res.headers.set("Location", f"/items/{item.id}");
                return res;
            } catch (e in [JsonError, DecodeError]) {
                return try Response.withJson(Problem { error = e.message() }, 400);
            }
        }
        if (path.startsWith("/items/")) {
            let suffix = path.splitOnce("/items/")!.1;
            if (let id = try? int.parse(suffix)) {
                for (item in this.items) {
                    if (item.id == id) {
                        return try Response.withJson(item);
                    }
                }
                return try Response.withJson(Problem { error = f"no item {id}" }, 404);
            }
            return try Response.withJson(Problem { error = f"bad id '{suffix}'" }, 400);
        }
        return try Response.withJson(Problem { error = f"no {path}" }, 404);
    }
}

fn main(): void throws Error {
    let store = ItemStore.seeded();
    for (path in ["/items", "/items/1", "/items/9", "/items/abc"]) {
        let res = try store.handle(Request.get(try Uri.parse("http://localhost" + path)));
        println(f"{res.status.code} {try res.text()}");
    }
}
```

```output
200 [{"id":1,"name":"Brot","price":2.5}]
200 {"id":1,"name":"Brot","price":2.5}
404 {"error":"no item 9"}
400 {"error":"bad id 'abc'"}
```

Notice two idioms at work here:
- **Grouped and block-scoped imports**: the top-level `import std { ... };` groups submodules into
  one tree, while `import std.json { JsonError };` and `import std.codec { DecodeError };` live
  right inside `handle`, scoped to the method that catches them.
- **Single-threaded cooperative safety**: `std.http.Server` spawns one task per connection on the
  current thread's scheduler. Because tasks only yield at wait points (`await`, I/O, channels),
  `this.items.push(...)` runs atomically without a lock. If you spread request handlers across an
  OS thread pool (`std.thread.Pool`), wrap the shared store in `std.sync.RwLock` or `Mutex`.

Because `handle` is just a method taking a `Request` and returning a `Response`, unit tests can
exercise every route in-process with `Request.get` / `Request.post` without opening a socket:

```lyric,no_run
import std {
    http { Request, Response },
    test { assertEq },
    uri { Uri },
};

fn echoPath(req: Request): Response {
    return Response.withText(req.uri.path);
}

@Test
fn echoesRequestPath() {
    let res = echoPath(Request.get(try! Uri.parse("http://localhost/health")));
    assertEq(res.status.code, 200);
    assertEq(try! res.text(), "/health");
}
```

## Serving in a structured `TaskScope`

`Server.bind` opens the listening socket (port `0` asks the OS for any free ephemeral port, which
`localAddr()` reveals). `serve` loops accepting connections until `shutdown()` closes the
listener. Running `serve` inside a `using let scope = TaskScope.new();` guarantees the server task
never outlives the block, and pairing it with `defer server.shutdown();` ensures the listener is
closed even if a client call throws:

```lyric
import std {
    http { Client, Method, Request, Response, Server },
    io { println },
    net { IpAddr, SocketAddr },
    task { TaskScope },
    uri { Uri },
};

fn handle(req: Request): Response throws Error {
    if (req.method == Method.Post) {
        let body = try req.text();
        let res = Response.withText(f"created:{body}", 201);
        res.headers.set("Location", "/items/3");
        return res;
    }
    return Response.withText(f"you asked for {req.uri.path}");
}

fn main(): void throws Error {
    var server = try Server.bind(SocketAddr { ip = IpAddr.V4(127, 0, 0, 1), port = 0 });
    let base = f"http://127.0.0.1:{(try server.localAddr()).port}";

    {
        using let scope = TaskScope.new();
        defer server.shutdown();

        let _ = scope.spawn(() => {
            try server.serve(handle);
        });

        var client = Client.new();
        defer client.close();

        let getRes = try client.get(try Uri.parse(base + "/items"));
        println(f"{getRes.status.code} {try getRes.text()}");

        var postReq = Request.get(try Uri.parse(base + "/items"));
        postReq.method = Method.Post;
        postReq.setText("Milch");
        let postRes = try client.send(postReq);
        println(f"{postRes.status.code} {postRes.headers.get("Location") ?? "-"} {try postRes.text()}");
    }
}
```

```output
200 you asked for /items
201 /items/3 created:Milch
```

> **Note:** Cleanup statements in a block run in **reverse declaration order** (LIFO). Because
> `using let scope = TaskScope.new();` is declared before `defer server.shutdown();`, leaving the
> block first calls `server.shutdown()` (waking `serve` from `accept()`), and then runs
> `scope.close()`, which awaits the `serve` task until all in-flight responses finish.

## Graceful shutdown with OS signals

When started with a port on the command line, a long-lived service waits for `Interrupt` (Ctrl-C)
or `Terminate` via `std.os.signals` — which exposes OS signals as a `Channel<Signal>` — and then
calls `server.shutdown()` before `TaskScope` drains active requests:

```lyric,no_run
import std {
    http { Request, Response, Server },
    io { eprintln },
    net { IpAddr, SocketAddr },
    os { Signal, args, signals },
    task { TaskScope },
};

fn handle(req: Request): Response {
    return Response.withText(f"hello from {req.uri.path}\n");
}

fn main(): void throws Error {
    let argv = args();
    let port: uint16 = if (argv.length() > 1) (try int.parse(argv[1])) as uint16 else 8080u16;
    var server = try Server.bind(SocketAddr { ip = IpAddr.V4(127, 0, 0, 1), port = port });
    eprintln(f"serving on http://127.0.0.1:{(try server.localAddr()).port}/");

    using let scope = TaskScope.new();
    defer server.shutdown();
    let _ = scope.spawn(() => {
        try server.serve(handle);
    });

    let stop = signals(Signal.Interrupt, Signal.Terminate);
    defer stop.close();
    let _ = try stop.recv();
}
```

Because `defer stop.close();` unsubscribes the signal watcher cleanly on exit, and
`defer server.shutdown()` + `using let scope` finish all in-flight requests before the process
exits with code `0`.

The next chapter covers how to test, benchmark, format, and document such packages:
[Testing and tools](testing-and-tools.md).
