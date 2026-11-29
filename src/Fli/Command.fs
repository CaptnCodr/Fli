namespace Fli

[<AutoOpen>]
module Command =

    open Domain
    open Helpers
    open Extensions
    open System
    open System.IO
    open System.Text
    open System.Diagnostics
    open System.Runtime.InteropServices
    open System.Threading

    let private getAvailablePwshExe () =
        match RuntimeInformation.IsOSPlatform(OSPlatform.Windows) with
        | true -> "pwsh.exe"
        | false -> "pwsh"

    let private shellToProcess (shell: Shells) (input: string option) =
        match shell with
        | CMD -> "cmd.exe", (if input.IsNone then "/c" else "/k")
        | PS -> "powershell.exe", "-Command"
        | PWSH -> getAvailablePwshExe (), "-Command"
        | WSL -> "wsl.exe", "--"
        | SH -> "sh", "-c"
        | BASH -> "bash", "-c"
        | ZSH -> "zsh", "-c"
        | CUSTOM(shell, flag) -> shell, flag

    let private getArguments arguments executable =
        match arguments with
        | Some(Arguments a) ->
            let args = (a |> Option.defaultValue "")
            ProcessStartInfo(executable, args)
        | Some(ArgumentList list) ->
#if NET
            ProcessStartInfo(executable, (list |> Option.defaultValue [||]))
#else
            ProcessStartInfo(executable, ArgumentList(list).toString())
#endif
        | None -> ProcessStartInfo(executable, "")

    let private createProcess executable arguments openDefault =
        let processInfo = getArguments arguments executable
        processInfo.CreateNoWindow <- true
        processInfo.UseShellExecute <- openDefault
        processInfo.RedirectStandardInput <- not openDefault
        processInfo.RedirectStandardOutput <- not openDefault
        processInfo.RedirectStandardError <- not openDefault
        processInfo

    let private trim (s: string) = s.TrimEnd([| '\r'; '\n' |])

    let returnOr (sb: StringBuilder) (output: string) =
        match (sb.ToString(), output) with
        | t, _ when t.Length > 0 -> t
        | _, o when o.Length > 0 -> o
        | _, _ -> ""

    /// Exit code reported by a cancelled command when KillOnCancel is enabled.
    [<Literal>]
    let cancellationExitCode = 124

#if NET
    let private startProcessAsync
        (inFunc: Process -> Tasks.Task<unit>)
        (outFunc: string -> unit)
        cancellationToken
        (onStart: (int -> unit) option)
        killOnCancel
        psi
        =
        async {
            let proc = Process.Start(startInfo = psi)
            onStart |> Option.iter (fun callback -> callback proc.Id)
            do! proc |> inFunc |> Async.AwaitTask

            let sbStd = StringBuilder()
            let sbErr = StringBuilder()

            proc.OutputDataReceived.AddHandler(
                DataReceivedEventHandler(fun s e ->
                    use o = proc.StandardOutput
                    sbStd.Append(o.ReadToEnd()) |> ignore)
            )

            proc.ErrorDataReceived.AddHandler(
                DataReceivedEventHandler(fun s e ->
                    use o = proc.StandardError
                    sbErr.Append(o.ReadToEnd()) |> ignore)
            )

            let buildOutput exitCode text error =
                {
                    Id = proc.Id
                    Text = text |> trim |> toOption
                    ExitCode = exitCode
                    Error = error |> trim |> toOption
                }

            let mutable cancelledOutput: Output option = None

            try
                do! proc.WaitForExitAsync(cancellationToken) |> Async.AwaitTask
            with :? OperationCanceledException ->
                if killOnCancel then
                    try
                        proc.Kill(true)
                    with _ ->
                        ()

                    try
                        proc.WaitForExit()
                    with _ ->
                        ()

                    let text = returnOr sbStd ""
                    let error = returnOr sbErr ""
                    let errorText = if error.Length > 0 then error else "operation cancelled"

                    do text |> outFunc

                    cancelledOutput <- Some(buildOutput cancellationExitCode text errorText)

            match cancelledOutput with
            | Some output -> return output
            | None ->
                cancellationToken.ThrowIfCancellationRequested()
                let! stdOut = proc.StandardOutput.ReadToEndAsync() |> Async.AwaitTask
                let text = returnOr sbStd stdOut

                let! stdError = proc.StandardError.ReadToEndAsync() |> Async.AwaitTask
                let error = returnOr sbErr stdError

                do text |> outFunc

                return buildOutput proc.ExitCode text error
        }
        |> Async.StartAsTask
        |> Async.AwaitTask
#endif

    let private startProcess
        (onStart: (int -> unit) option)
        (inputFunc: Process -> unit)
        (outputFunc: string -> unit)
        (isStreaming: bool)
        psi
        =
        let proc = Process.Start(startInfo = psi)
        onStart |> Option.iter (fun callback -> callback proc.Id)
        proc |> inputFunc

        let mutable text =
            if psi.UseShellExecute |> not && isStreaming |> not then
                proc.StandardOutput.ReadToEnd()
            else
                proc.BeginOutputReadLine()
                ""

        let mutable error =
            if psi.UseShellExecute |> not && isStreaming |> not then
                proc.StandardError.ReadToEnd()
            else
                proc.BeginErrorReadLine()
                ""

        proc.OutputDataReceived.Add(fun args -> outputFunc args.Data)
        proc.ErrorDataReceived.Add(fun args -> outputFunc args.Data)

        proc.WaitForExit()

        if isStreaming |> not then
            text |> outputFunc

        {
            Id = proc.Id
            Text = text |> trim |> toOption
            ExitCode = proc.ExitCode
            Error = error |> trim |> toOption
        }


    let private checkVerb (verb: string option) (executable: string) =
        match verb with
        | Some v ->
            let verbs = ProcessStartInfo(executable).Verbs

            if not (verbs |> Array.contains v) then
                $"""Unknown verb '{v}'. Possible verbs on '{executable}': {verbs |> String.concat ", "}"""
                |> ArgumentException
                |> raise
        | None -> ()

    let private addEnvironmentVariables (variables: (string * string) list option) (psi: ProcessStartInfo) =
        if psi.UseShellExecute |> not then
            ((variables |> Option.defaultValue [] |> List.iter psi.Environment.Add), psi)
            |> snd
        else
            psi

    let private addCredentials (credentials: Credentials option) (psi: ProcessStartInfo) =
        match credentials with
        | Some(Credentials(domain, username, password)) ->
            psi.UserName <- username

            if RuntimeInformation.IsOSPlatform(OSPlatform.Windows) then
                psi.Domain <- domain
                psi.Password <- (password |> toSecureString)

            psi
        | None -> psi

    let private writeInput (input: string option) (p: Process) =
        match input with
        | Some inputText ->
            try
                use sw = p.StandardInput
                inputText |> sw.WriteLine
                sw.Flush()
                sw.Close()
            with :? IOException as ex when ex.GetType() = typedefof<IOException> ->
                ()
        | None -> ()

    let private writeInputAsync (input: string option) (p: Process) =
        async {
            match input with
            | Some inputText ->
                try
                    use sw = p.StandardInput
                    do! inputText |> sw.WriteLineAsync |> Async.AwaitTask
                    do! sw.FlushAsync() |> Async.AwaitTask
                    sw.Close()
                with :? IOException as ex when ex.GetType() = typedefof<IOException> ->
                    ()
            | None -> ()
        }
        |> Async.StartAsTask

    let private writeOutput (outputType: Outputs option) (output: string) =
        match outputType with
        | Some(o) ->
            match o with
            | Outputs.File(file) -> File.WriteAllText(file, output)
            | Outputs.StringBuilder(stringBuilder) -> output |> stringBuilder.Append |> ignore
            | Outputs.Custom(func) -> func.Invoke(output)
            | Outputs.Stream(stream) ->
                stream.WriteLine(output)
                stream.Flush()
        | None -> ()

    let private setupCancellationToken (cancelAfter: int option) =
        let cts = new CancellationTokenSource()

        match cancelAfter with
        | None -> ()
        | Some ca -> cts.CancelAfter(ca)

        cts.Token

    let private quoteBashCommand (context: ShellContext) =
        let noQuoteNeeded = [| Shells.CMD; Shells.PWSH; Shells.PS; Shells.WSL |]

        match Array.contains context.config.Shell noQuoteNeeded with
        | true -> context.config.Command |> Option.defaultValue ""
        | false -> context.config.Command |> Option.defaultValue "" |> (fun s -> $"\"{s}\"")

    let private getProcessWindowStyle (windowStyle: WindowStyle) =
        match windowStyle with
        | Hidden -> ProcessWindowStyle.Hidden
        | Maximized -> ProcessWindowStyle.Maximized
        | Minimized -> ProcessWindowStyle.Minimized
        | Normal -> ProcessWindowStyle.Normal

    type Command =
        static member internal buildProcess(context: ShellContext) =
            let proc, flag = (context.config.Shell, context.config.Input) ||> shellToProcess
            let command = context |> quoteBashCommand
            let args = Arguments(Some $"""{flag} {command}""")

            (createProcess proc (Some args) false)
                .With(WorkingDirectory = (context.config.WorkingDirectory |> Option.defaultValue ""))
                .With(StandardOutputEncoding = (context.config.Encoding |> Option.defaultValue null))
                .With(StandardErrorEncoding = (context.config.Encoding |> Option.defaultValue null))
                .With(WindowStyle = getProcessWindowStyle (context.config.WindowStyle |> Option.defaultValue Hidden))
#if NET
                .With(StandardInputEncoding = (context.config.Encoding |> Option.defaultValue null))
#endif
            |> addEnvironmentVariables context.config.EnvironmentVariables

        static member internal buildProcess(context: ExecContext) =
            checkVerb context.config.Verb context.config.Program

            let openDefault =
                context.config.Arguments.IsNone
                && context.config.EnvironmentVariables.IsNone
                && context.config.Input.IsNone

            (createProcess context.config.Program context.config.Arguments openDefault)
                .With(Verb = (context.config.Verb |> Option.defaultValue null))
                .With(WorkingDirectory = (context.config.WorkingDirectory |> Option.defaultValue ""))
                .With(UserName = (context.config.UserName |> Option.defaultValue ""))
                .With(StandardOutputEncoding = (context.config.Encoding |> Option.defaultValue null))
                .With(StandardErrorEncoding = (context.config.Encoding |> Option.defaultValue null))
                .With(WindowStyle = getProcessWindowStyle (context.config.WindowStyle |> Option.defaultValue Hidden))
#if NET
                .With(StandardInputEncoding = (context.config.Encoding |> Option.defaultValue null))
#endif
            |> addCredentials context.config.Credentials
            |> addEnvironmentVariables context.config.EnvironmentVariables

        /// Stringifies shell + opening flag and given command.
        static member toString(context: ShellContext) =
            let proc, flag = (context.config.Shell, context.config.Input) ||> shellToProcess
            let command = context |> quoteBashCommand
            $"""{proc} {flag} {command}"""

        /// Stringifies executable + arguments.
        static member toString(context: ExecContext) =
            let args =
                if context.config.Arguments.IsSome then
                    context.config.Arguments.Value.toString ()
                else
                    ""

            $"""{context.config.Program} {args}"""

        /// Executes the given context as a new process.
        static member execute(context: ShellContext) =
            let isStreaming: bool =
                match context.config.Output with
                | Some s -> s.IsStream
                | _ -> false

            context
            |> Command.buildProcess
            |> startProcess
                context.config.OnStart
                (writeInput context.config.Input)
                (writeOutput context.config.Output)
                isStreaming

        /// Executes the given context as a new process.
        static member execute(context: ExecContext) =
            let isStreaming: bool =
                match context.config.Output with
                | Some s -> s.IsStream
                | _ -> false

            context
            |> Command.buildProcess
            |> startProcess
                context.config.OnStart
                (writeInput context.config.Input)
                (writeOutput context.config.Output)
                isStreaming

#if NET
        /// Executes the given context as a new process asynchronously.
        static member executeAsync(context: ShellContext, ?cancellationToken: CancellationToken) =
            let ct =
                defaultArg cancellationToken (setupCancellationToken context.config.CancelAfter)

            context
            |> Command.buildProcess
            |> startProcessAsync
                (writeInputAsync context.config.Input)
                (writeOutput context.config.Output)
                ct
                context.config.OnStart
                context.config.KillOnCancel

        /// Executes the given context as a new process asynchronously.
        static member executeAsync(context: ExecContext, ?cancellationToken: CancellationToken) =
            let ct =
                defaultArg cancellationToken (setupCancellationToken context.config.CancelAfter)

            context
            |> Command.buildProcess
            |> startProcessAsync
                (writeInputAsync context.config.Input)
                (writeOutput context.config.Output)
                ct
                context.config.OnStart
                context.config.KillOnCancel
#endif
