# Read a typed RPC rejection

A server asks a caller to wait 30 seconds. Encode that refusal as JSON,
recover the delay as an integer, then try a broken response. Both halves
run locally without a server or generated client.

## Run the example

Save this as `first.fsx`. With the .NET 10 SDK installed, run
`dotnet fsi --exec first.fsx` from the same directory. The first run needs
access to NuGet to restore the package version pinned below.

```fsharp
#r "nuget: Fuaran.RPC, 0.3.0"

open Fuaran.RPC

let rejection = CallError.Rejected(Category.RateLimit 30, "Try again later")

let body =
    match Envelope.write rejection with
    | Ok json -> json
    | Error why -> failwith why

let describe text =
    match Envelope.read text with
    | Ok (CallError.Rejected(Category.RateLimit seconds, message)) ->
        printfn "%s (%d seconds)" message seconds
    | Ok other -> printfn "Another call error: %A" other
    | Error _ -> printfn "Invalid error envelope"

describe body
describe "not JSON"
```

Expected output

```text
Try again later (30 seconds)
Invalid error envelope
```

## Read the result

`Ok` means the error envelope was read successfully, even though the call itself was rejected. The first pattern extracts the message and the waiting time from that rejection. The string `"not JSON"` cannot be read as an error envelope, so it matches the `Error` case.

Try changing `RateLimit 30` to `RateLimit 60` and run the example again. The first line will read `Try again later (60 seconds)`. The second will still read `Invalid error envelope` because its input hasn’t changed.

## Choose what the caller should do

| Result from `Envelope.read` | What you know | Next step |
| --- | --- | --- |
| `Ok (CallError.Rejected (...))` | A valid rejection arrived. | Match its category to decide what to show or when to try again. |
| `Ok other` | A different call error arrived. | Handle that case separately. A rate limit cannot be assumed. |
| `Error _` | The text could not be read as an error envelope. | Handle the decoding problem locally. There is no trusted retry delay here. |

For example, `Ok (CallError.Decode ...)` reports a decoding problem
described by the other end. The outer `Ok` still tells you that you read
its report successfully. In contrast, the last line passes invalid JSON
straight to the reader.

## Move from JSON to a call

On the server, use `Fuaran.RPC.Server` to route a request to a handler and
return a typed error when the handler declines it, or mount a registered
`ServerTable` in ASP.NET Core with `Fuaran.RPC.AspNetCore` (`RpcAdapter.map`
or `RpcAdapter.mapAsync` for asynchronous authentication and `401`
`WWW-Authenticate` challenges). With `Fuaran.RPC.Client`,
pass the client and a generated call to `Client.send`. Match the returned
`Result` to handle a success or a `CallError`.
That path also handles transport failures. Calling `Envelope.read` directly
here isolates just the error body so you can test it with fixed inputs.

[Back to the package overview](../README.md)
