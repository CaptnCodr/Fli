module Fli.Tests.ExecContext.ExecCommandCancellationUnixTests

open NUnit.Framework
open FsUnit
open Fli
open System
open System.Diagnostics

[<Test>]
let ``KillOnCancel defaults to false`` () =
    cli {
        Shell BASH
        Command "echo test"
    }
    |> _.config.KillOnCancel
    |> should equal false

[<Test>]
let ``OnStart receives the process id`` () =
    let mutable startedPid = 0

    cli {
        Shell BASH
        Command "echo test"
        OnStart(fun pid -> startedPid <- pid)
    }
    |> Command.execute
    |> ignore

    startedPid |> should be (greaterThan 0)

[<Test>]
[<Platform("Linux,Unix,MacOsX")>]
let ``KillOnCancel kills the child on cancellation and reports the cancellation exit code`` () =
    let mutable startedPid = 0

    let output =
        cli {
            Shell BASH
            Command "sleep 30"
            CancelAfter 1000
            KillOnCancel true
            OnStart(fun pid -> startedPid <- pid)
        }
        |> Command.executeAsync
        |> Async.RunSynchronously

    startedPid |> should be (greaterThan 0)
    output.Id |> should equal startedPid
    output.ExitCode |> should equal Command.cancellationExitCode

    let stillAlive =
        try
            use proc = Process.GetProcessById startedPid
            not proc.HasExited
        with :? ArgumentException ->
            false

    stillAlive |> should equal false
