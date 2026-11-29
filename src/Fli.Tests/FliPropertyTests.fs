module Fli.Tests.FliPropertyTests

open FsCheck
open FsCheck.NUnit
open Fli
open System.Diagnostics

/// Property-based preparation for the watchdog implementation. The watchdog
/// builds commands with Fli and relies on cancellation never orphaning a child;
/// these properties pin both behaviours across generated inputs.

[<Property>]
let ``KillOnCancel stays off unless requested`` (shell: Shells) (command: string) =
    cli {
        Shell shell
        Command command
    }
    |> fun context -> context.config.KillOnCancel = false

[<Property>]
let ``OnStart receives the same id that execute reports`` (command: string) =
    if System.String.IsNullOrEmpty command then
        true
    else
        let mutable startedPid = 0

        let output =
            cli {
                Shell BASH
                Command command
                OnStart(fun pid -> startedPid <- pid)
            }
            |> Command.execute

        startedPid = output.Id

[<Property>]
let ``toString keeps the program and every argument in order`` (program: string) (arguments: string list) =
    // Fli escapes embedded quotes when rendering arguments, so the raw text
    // is not expected to appear verbatim. Restrict the generator to plain
    // visible text for this order-preserving property.
    let safe (text: string) =
        not (System.String.IsNullOrEmpty text)
        && not (text.Contains "\"")
        && (text |> Seq.forall (fun character -> not (System.Char.IsControl character)))

    let valid = safe program && (arguments |> List.forall safe)

    if not valid then
        true
    else
        let rendered =
            cli {
                Exec program
                Arguments arguments
            }
            |> Command.toString

        let positions = arguments |> List.map (fun argument -> rendered.IndexOf argument)

        rendered.StartsWith program
        && (positions |> List.forall (fun position -> position >= 0))
        && (positions
            |> List.pairwise
            |> List.forall (fun (before, after) -> before < after))

[<Property(MaxTest = 5)>]
let ``cancelling with KillOnCancel always kills the child and reports 124`` (delaySeed: int) =
    let seconds = abs (delaySeed % 3) + 1
    let mutable startedPid = 0

    let output =
        cli {
            Shell BASH
            Command(sprintf "sleep %d" seconds)
            CancelAfter 10
            KillOnCancel true
            OnStart(fun pid -> startedPid <- pid)
        }
        |> Command.executeAsync
        |> Async.RunSynchronously

    let stillAlive =
        try
            use proc = Process.GetProcessById startedPid
            not proc.HasExited
        with :? System.ArgumentException ->
            false

    output.ExitCode = Command.cancellationExitCode
    && output.Id = startedPid
    && not stillAlive
