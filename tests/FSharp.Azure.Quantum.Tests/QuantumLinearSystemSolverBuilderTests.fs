namespace FSharp.Azure.Quantum.Tests

open Xunit
open FSharp.Azure.Quantum
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.QuantumLinearSystemSolver

/// Admission of linear-system (HHL) problems against the backend's runnable qubits.
/// Only validation runs here: no circuit is simulated.
module QuantumLinearSystemSolverBuilderTests =

    /// 32×32 diagonal system with 16 eigenvalue qubits: 16 + 5 + 1 = 22 qubits.
    let private wideProblem (stub: BackendAbstraction.IQuantumBackend) =
        linearSystemSolver {
            diagonalMatrix [ for i in 1..32 -> float i ]
            vector [ for _ in 1..32 -> 1.0 ]
            eigenvalueQubits 16
            backend stub
        }

    [<Fact>]
    let ``A 22-qubit system is admitted when the backend declares no limit`` () =
        let stub = CapacityStubBackend("unlimited-stub", None)

        match wideProblem stub with
        | Ok problem ->
            Assert.Equal(32, problem.Matrix.Dimension)
            Assert.Equal(16, problem.EigenvalueQubits)
            Assert.Equal(0, stub.Requests)
        | Error e -> Assert.Fail($"the backend declares no limit, got {e.Message}")

    [<Fact>]
    let ``A system wider than the backend runs is refused naming the backend and its limit`` () =
        let stub = CapacityStubBackend("stub-20", Some 20)

        match wideProblem stub with
        | Ok _ -> Assert.Fail("22 qubits on a 20-qubit backend must be refused")
        | Error e ->
            Assert.Contains("needs 22 qubits", e.Message)
            Assert.Contains("'stub-20'", e.Message)
            Assert.Contains("runs at most 20", e.Message)
            Assert.Equal(0, stub.Requests)

    [<Fact>]
    let ``Solve refuses a system wider than the backend before running a circuit`` () =
        let stub = CapacityStubBackend("stub-4", Some 4)

        // 2 eigenvalue + 1 solution + 1 ancilla fits; the builder's own default of 4
        // eigenvalue qubits does not.
        let problem: LinearSystemProblem =
            match
                linearSystemSolver {
                    diagonalMatrix [ 2.0; 4.0 ]
                    vector [ 1.0; 1.0 ]
                    eigenvalueQubits 2
                    backend stub
                }
            with
            | Ok p -> p
            | Error e -> failwith e.Message

        match solve { problem with EigenvalueQubits = 4 } with
        | Ok _ -> Assert.Fail("6 qubits on a 4-qubit backend must be refused")
        | Error e ->
            Assert.Contains("runs at most 4", e.Message)
            Assert.Equal(0, stub.Requests)

    /// Wide hardware stand-in: no qubit limit, refuses incremental application, answers every
    /// circuit with `counts` (character q = qubit q) and simulates nothing.
    type private HistogramBackend(counts: Map<string, int>) =
        let incremental () : Result<QuantumState, QuantumError> =
            Error(QuantumError.OperationError("ApplyOperation", "does not support incremental ApplyOperation"))

        let widths = ResizeArray<int>()
        member _.Widths = List.ofSeq widths

        interface BackendAbstraction.IQuantumBackend with
            member _.ExecuteToState circuit =
                widths.Add circuit.NumQubits
                Ok(QuantumState.MeasurementHistogram(counts, circuit.NumQubits))

            member _.NativeStateType = QuantumStateType.GateBased
            member _.ApplyOperation _ _ = incremental ()
            // What cloud hardware claims: gates, never a native algorithm intent.
            member _.SupportsOperation operation =
                match operation with
                | BackendAbstraction.QuantumOperation.Algorithm _ -> false
                | _ -> true
            member _.Name = "histogram-stub"
            member _.InitializeState _ = Error(QuantumError.OperationError("InitializeState", "not simulated"))

            member this.ExecuteToStateAsync circuit _ =
                System.Threading.Tasks.Task.FromResult(
                    (this :> BackendAbstraction.IQuantumBackend).ExecuteToState circuit
                )

            member _.ApplyOperationAsync _ _ _ = System.Threading.Tasks.Task.FromResult(incremental ())

    [<Fact>]
    let ``A 32-qubit system runs on a backend that declares no limit and is read from its counts`` () =
        // 30 eigenvalue + 1 solution + 1 ancilla. Ancilla = qubit 31, solution = qubit 30.
        let key (ones: int list) =
            System.String(Array.init 32 (fun q -> if List.contains q ones then '1' else '0'))

        let stub =
            HistogramBackend(Map.ofList [ key [ 31 ], 80; key [ 30; 31 ], 20; key [], 900 ])

        let solution =
            linearSystemSolver {
                diagonalMatrix [ 2.0; 4.0 ]
                vector [ 1.0; 1.0 ]
                eigenvalueQubits 30
                backend stub
            }
            |> Result.bind solve

        match solution with
        | Error e -> Assert.Fail($"a backend without a limit runs 32 qubits, got {e.Message}")
        | Ok s ->
            Assert.Equal<int list>([ 32 ], stub.Widths)
            Assert.Equal(0.1, s.SuccessProbability, 12)
            let amplitudes = s.SolutionAmplitudes |> Option.defaultValue Map.empty
            Assert.Equal(sqrt 0.8, amplitudes[0].Magnitude, 12)
            Assert.Equal(sqrt 0.2, amplitudes[1].Magnitude, 12)

    [<Fact>]
    let ``A non-diagonal matrix with more eigenvalue qubits than its inversion can multiplex is refused`` () =
        let stub = HistogramBackend(Map.empty)

        let build qubits =
            linearSystemSolver {
                matrix [ [ 2.0; 1.0 ]; [ 1.0; 2.0 ] ]
                vector [ 1.0; 0.0 ]
                eigenvalueQubits qubits
                backend stub
            }

        for qubits in [ 21; 31; 32 ] do
            match build qubits with
            | Error(QuantumError.ValidationError("EigenvalueQubits", reason)) -> Assert.Contains("2^k", reason)
            | other -> Assert.Fail($"%d{qubits} eigenvalue qubits: expected a refusal, got %A{other}")

        Assert.Empty(stub.Widths)
        Assert.True(Result.isOk (build FSharp.Azure.Quantum.Algorithms.HHL.MaxEigenvalueQubits))
