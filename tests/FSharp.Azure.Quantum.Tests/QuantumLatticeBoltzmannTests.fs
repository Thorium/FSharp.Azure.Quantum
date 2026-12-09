namespace FSharp.Azure.Quantum.Tests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open FSharp.Azure.Quantum
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Core.BackendAbstraction
open FSharp.Azure.Quantum.Algorithms
open FSharp.Azure.Quantum.Algorithms.QuantumLatticeBoltzmann
open FSharp.Azure.Quantum.Backends
open FSharp.Azure.Quantum.LocalSimulator

/// Backends for the whole-circuit route: both refuse incremental application.
module private QlbmBackends =

    let incrementalRefusal () : Result<QuantumState, QuantumError> =
        Error(
            QuantumError.OperationError(
                "ApplyOperation",
                "test backend does not support incremental ApplyOperation. Use ExecuteToState with a complete circuit instead."
            )
        )

    /// Runs the circuit on the local simulator and returns `shots` seeded samples as counts.
    type SamplingBackend(shots: int, seed: int) =
        let inner = LocalBackend.LocalBackend() :> IQuantumBackend

        interface IQuantumBackend with
            member _.ExecuteToState circuit =
                inner.ExecuteToState circuit
                |> Result.map (fun state ->
                    let n = QuantumState.numQubits state
                    let rng = Random seed

                    let sv =
                        match state with
                        | QuantumState.StateVector sv -> sv
                        | _ -> failwith "state vector expected"

                    let p = Measurement.getProbabilityDistribution sv
                    let cumulative = Array.scan (+) 0.0 p |> Array.tail

                    let counts =
                        Array.init shots (fun _ ->
                            let k = Array.BinarySearch(cumulative, rng.NextDouble())
                            min (p.Length - 1) (if k >= 0 then k + 1 else ~~~k))
                        |> Array.countBy id
                        |> Array.map (fun (k, c) -> Convert.ToString(k, 2).PadLeft(n, '0'), c)
                        |> Map.ofArray

                    CloudBackendHelpers.histogramToQuantumState counts n)

            member _.NativeStateType = QuantumStateType.GateBased
            member _.ApplyOperation _ _ = incrementalRefusal ()
            member _.SupportsOperation operation =
                match operation with
                | QuantumOperation.Algorithm _ -> false
                | _ -> true
            member _.Name = "sampling whole-circuit test backend"
            member _.InitializeState n = inner.InitializeState n

            member this.ExecuteToStateAsync circuit _ =
                Task.FromResult((this :> IQuantumBackend).ExecuteToState circuit)

            member _.ApplyOperationAsync _ _ _ = Task.FromResult(incrementalRefusal ())

    /// Wide hardware stand-in: declares no qubit limit, simulates nothing, and answers every
    /// circuit with `counts` (keys: character q = qubit q) as a measurement histogram.
    type HistogramBackend(counts: int -> Map<string, int>) =
        let widths = ResizeArray<int>()
        member _.Widths = List.ofSeq widths

        interface IQuantumBackend with
            member _.ExecuteToState circuit =
                widths.Add circuit.NumQubits
                Ok(QuantumState.MeasurementHistogram(counts circuit.NumQubits, circuit.NumQubits))

            member _.NativeStateType = QuantumStateType.GateBased
            member _.ApplyOperation _ _ = incrementalRefusal ()
            member _.SupportsOperation operation =
                match operation with
                | QuantumOperation.Algorithm _ -> false
                | _ -> true
            member _.Name = "histogram test backend"
            member _.InitializeState _ = Error(QuantumError.OperationError("InitializeState", "not simulated"))

            member this.ExecuteToStateAsync circuit _ =
                Task.FromResult((this :> IQuantumBackend).ExecuteToState circuit)

            member _.ApplyOperationAsync _ _ _ = Task.FromResult(incrementalRefusal ())

    /// Hardware semantics for circuits with mid-circuit resets: every shot is its own run of the
    /// whole circuit on the local simulator (each Reset samples afresh), measured once.
    type PerShotBackend(shots: int, seed: int) =
        let inner = LocalBackend.LocalBackend() :> IQuantumBackend
        let rng = Random seed

        interface IQuantumBackend with
            member _.ExecuteToState circuit =
                let n = circuit.NumQubits

                let outcomes =
                    Array.init shots (fun _ ->
                        match inner.ExecuteToState circuit with
                        | Ok(QuantumState.StateVector sv) ->
                            let p = Measurement.getProbabilityDistribution sv
                            let r = rng.NextDouble()
                            let cumulative = Array.scan (+) 0.0 p |> Array.tail
                            let k = Array.BinarySearch(cumulative, r)
                            min (p.Length - 1) (if k >= 0 then k + 1 else ~~~k)
                        | other -> failwith $"state vector expected, got %A{other}")

                let counts =
                    outcomes
                    |> Array.countBy id
                    |> Array.map (fun (k, c) -> Convert.ToString(k, 2).PadLeft(n, '0'), c)
                    |> Map.ofArray

                Ok(CloudBackendHelpers.histogramToQuantumState counts n)

            member _.NativeStateType = QuantumStateType.GateBased
            member _.ApplyOperation _ _ = incrementalRefusal ()

            member _.SupportsOperation operation =
                match operation with
                | QuantumOperation.Algorithm _ -> false
                | _ -> true

            member _.Name = "per-shot whole-circuit test backend"
            member _.InitializeState n = inner.InitializeState n

            member this.ExecuteToStateAsync circuit _ =
                Task.FromResult((this :> IQuantumBackend).ExecuteToState circuit)

            member _.ApplyOperationAsync _ _ _ = Task.FromResult(incrementalRefusal ())

    /// Applies gates one at a time without simulating: every run ends in the basis state with
    /// `failedQubit` set (a failure counter that is not 0), so no run passes its collisions.
    type FailedCollisionBackend(failedQubit: int) =
        let inner = LocalBackend.LocalBackend() :> IQuantumBackend
        let mutable runs = 0
        member _.Runs = runs

        interface IQuantumBackend with
            member _.ExecuteToState _ = Error(QuantumError.OperationError("ExecuteToState", "not used"))
            member _.NativeStateType = QuantumStateType.GateBased
            member _.ApplyOperation _ state = Ok state

            member _.SupportsOperation operation =
                match operation with
                | QuantumOperation.Algorithm _ -> false
                | _ -> true

            member _.Name = "failed-collision test backend"

            member _.InitializeState n =
                runs <- runs + 1

                inner.InitializeState n
                |> Result.bind (inner.ApplyOperation(QuantumOperation.Gate(CircuitBuilder.X failedQubit)))

            member this.ExecuteToStateAsync circuit _ =
                Task.FromResult((this :> IQuantumBackend).ExecuteToState circuit)

            member _.ApplyOperationAsync _ state _ = Task.FromResult(Ok state)

    /// Key with '1' at the given qubits.
    let key (n: int) (ones: int list) =
        String(Array.init n (fun q -> if List.contains q ones then '1' else '0'))

/// Quantum lattice Boltzmann: circuits against the classical lattice dynamics, both execution
/// routes, wide readout and validation. Every simulated circuit here is at most 12 qubits.
module QuantumLatticeBoltzmannTests =

    open QlbmBackends

    let private ok =
        function
        | Ok v -> v
        | Error(e: QuantumError) -> failwith e.Message

    let private gaussian (n: int) (centre: float) (width: float) =
        Array.init n (fun x -> exp (-((float x - centre) ** 2.0) / (2.0 * width * width)))

    /// One gate-by-gate run: the density read exactly from the state (√P of the post-selected
    /// outcomes: velocity register, ancillas and counter 0; mirrored images summed; scaled to
    /// the mass) and the probability of those outcomes. With ancilla reuse a run whose resets
    /// failed a collision has probability 0 there.
    let private exactRun (problem: Problem) =
        let circuit = circuit problem |> ok
        let backend = LocalBackend.LocalBackend() :> IQuantumBackend
        let ops = CircuitBuilder.getGates circuit |> List.map QuantumOperation.Gate

        let sv =
            match backend.InitializeState circuit.QubitCount |> Result.bind (UnifiedBackend.applySequence backend ops) with
            | Ok(QuantumState.StateVector sv) -> sv
            | other -> failwith $"state vector expected, got %A{other}"

        let simAxis =
            Array.map2 (fun n b -> if b = NoFlux then n + 1 else n) problem.AxisQubits problem.Boundaries

        let shape = problem.AxisQubits |> Array.map (fun n -> 1 <<< n)
        let simShape = simAxis |> Array.map (fun n -> 1 <<< n)
        let roots = Array.zeroCreate (Array.fold (*) 1 shape)
        let mutable kept = 0.0

        for i in 0 .. (1 <<< Array.sum simAxis) - 1 do
            let simCell = cellOf simShape (int64 i)

            let cell =
                Array.init shape.Length (fun d ->
                    if simCell[d] < shape[d] then simCell[d] else simShape[d] - 1 - simCell[d])

            let index = int (cellIndex shape cell)
            let amplitude = (StateVector.getAmplitude i sv).Magnitude
            roots[index] <- roots[index] + amplitude
            kept <- kept + amplitude * amplitude

        let mass =
            match problem.Initial with
            | PointSource _ -> 1.0
            | Profiles profiles -> profiles |> Array.fold (fun acc p -> acc * Array.sum p) 1.0
            | Field values -> Array.sum values

        let total = Array.sum roots
        roots |> Array.map (fun r -> mass * r / total), kept

    let private exactDensity (problem: Problem) = exactRun problem |> fst

    /// With ancilla reuse: runs until one passes every collision, then its density.
    let private acceptedDensity (problem: Problem) =
        Seq.initInfinite (fun _ -> exactRun problem)
        |> Seq.take 500
        |> Seq.tryFind (fun (_, kept) -> kept > 0.0)
        |> Option.map fst
        |> Option.defaultWith (fun () -> failwith "no run passed every collision in 500 tries")

    let private cases: (string * Problem) list =
        let rng = Random 7

        [
            "D1Q2 point, periodic, ω = 1",
            {
                Lattice = D1Q2
                AxisQubits = [| 3 |]
                Boundaries = [| Periodic |]
                Relaxation = 1.0
                Velocity = [| 0.0 |]
                Steps = 4
                Initial = PointSource [| 3 |]
                AncillaReuse = false
            }
            "D1Q2 plume, flow, ω < 1",
            {
                Lattice = D1Q2
                AxisQubits = [| 3 |]
                Boundaries = [| Periodic |]
                Relaxation = 0.7
                Velocity = [| 0.4 |]
                Steps = 4
                Initial = Profiles [| gaussian 8 3.0 1.5 |]
                AncillaReuse = false
            }
            "D1Q3 plume, flow",
            {
                Lattice = D1Q3
                AxisQubits = [| 3 |]
                Boundaries = [| Periodic |]
                Relaxation = 0.8
                Velocity = [| 0.2 |]
                Steps = 3
                Initial = Profiles [| gaussian 8 3.0 1.5 |]
                AncillaReuse = false
            }
            "D1Q2 point, walls",
            {
                Lattice = D1Q2
                AxisQubits = [| 3 |]
                Boundaries = [| NoFlux |]
                Relaxation = 1.0
                Velocity = [| 0.0 |]
                Steps = 4
                Initial = PointSource [| 1 |]
                AncillaReuse = false
            }
            "D2Q4 plume, wall on x, flow along y",
            {
                Lattice = D2Q4
                AxisQubits = [| 2; 2 |]
                Boundaries = [| NoFlux; Periodic |]
                Relaxation = 0.9
                Velocity = [| 0.0; 0.3 |]
                Steps = 3
                Initial = Profiles [| gaussian 4 1.0 1.0; gaussian 4 2.0 1.0 |]
                AncillaReuse = false
            }
            "D2Q5 field, flow",
            {
                Lattice = D2Q5
                AxisQubits = [| 2; 2 |]
                Boundaries = [| Periodic; Periodic |]
                Relaxation = 0.6
                Velocity = [| 0.1; -0.2 |]
                Steps = 2
                Initial = Field(Array.init 16 (fun _ -> rng.NextDouble()))
                AncillaReuse = false
            }
            "D2Q4 field, walls on both axes",
            {
                Lattice = D2Q4
                AxisQubits = [| 2; 1 |]
                Boundaries = [| NoFlux; NoFlux |]
                Relaxation = 1.0
                Velocity = [| 0.0; 0.0 |]
                Steps = 3
                Initial = Field(Array.init 8 (fun _ -> rng.NextDouble()))
                AncillaReuse = false
            }
            "D3Q6 point, flow",
            {
                Lattice = D3Q6
                AxisQubits = [| 1; 1; 2 |]
                Boundaries = [| Periodic; Periodic; Periodic |]
                Relaxation = 1.0
                Velocity = [| 0.0; 0.1; 0.2 |]
                Steps = 2
                Initial = PointSource [| 0; 1; 2 |]
                AncillaReuse = false
            }
            "D3Q7 point, flow",
            {
                Lattice = D3Q7
                AxisQubits = [| 1; 1; 1 |]
                Boundaries = [| Periodic; Periodic; Periodic |]
                Relaxation = 0.8
                Velocity = [| 0.1; 0.0; 0.0 |]
                Steps = 2
                Initial = PointSource [| 0; 1; 1 |]
                AncillaReuse = false
            }
        ]

    let caseNames: obj[] seq = cases |> Seq.map (fun (name, _) -> [| box name |])

    let private case name = cases |> List.find (fst >> (=) name) |> snd

    [<Theory>]
    [<MemberData(nameof caseNames)>]
    let ``The post-selected circuit state is the classical lattice Boltzmann density`` (name: string) =
        let problem = case name
        let quantum = exactDensity problem
        let reference = classicalReference problem |> ok
        let worst = Array.map2 (fun q r -> abs (q - r)) quantum reference |> Array.max
        Assert.True(worst < 1e-12, $"{name}: largest difference {worst}")

    [<Theory>]
    [<MemberData(nameof caseNames)>]
    let ``The classical reference conserves mass`` (name: string) =
        let problem = case name
        let reference = classicalReference problem |> ok

        let mass =
            match problem.Initial with
            | PointSource _ -> 1.0
            | Profiles profiles -> profiles |> Array.fold (fun acc p -> acc * Array.sum p) 1.0
            | Field values -> Array.sum values

        Assert.Equal(mass, Array.sum reference, 10)

    [<Fact>]
    let ``A centred source between walls spreads symmetrically and keeps all its mass`` () =
        let problem =
            {
                Lattice = D1Q2
                AxisQubits = [| 3 |]
                Boundaries = [| NoFlux |]
                Relaxation = 1.0
                Velocity = [| 0.0 |]
                Steps = 6
                Initial = Profiles [| [| 0.0; 0.0; 0.0; 1.0; 1.0; 0.0; 0.0; 0.0 |] |]
                AncillaReuse = false
            }

        let density = exactDensity problem

        for x in 0..3 do
            Assert.Equal(density[x], density[7 - x], 12)

        Assert.Equal(2.0, Array.sum density, 10)

    [<Fact>]
    let ``At ω = 1 a collision uses one ancilla, otherwise two`` () =
        let baseProblem = case "D1Q2 point, periodic, ω = 1"
        let one = estimate baseProblem |> ok
        let two = estimate { baseProblem with Relaxation = 0.9 } |> ok
        Assert.Equal(3, one.Collisions)
        Assert.Equal(3, one.AncillaQubits)
        Assert.Equal(6, two.AncillaQubits)
        Assert.Equal(3 + 1 + 3, one.Qubits)

    [<Fact>]
    let ``Equal-weight lattices at rest need no collision normalisation`` () =
        for lattice, qubits in [ D1Q2, [| 2 |]; D2Q4, [| 1; 1 |]; D3Q6, [| 1; 1; 1 |] ] do
            let dims = qubits.Length

            let estimate =
                estimate
                    {
                        Lattice = lattice
                        AxisQubits = qubits
                        Boundaries = Array.create dims Periodic
                        Relaxation = 1.0
                        Velocity = Array.zeroCreate dims
                        Steps = 2
                        Initial = PointSource(Array.zeroCreate dims)
                        AncillaReuse = false
                    }
                |> ok

            Assert.Equal(1.0, estimate.CollisionNormalisation, 12)

    [<Fact>]
    let ``Sampled runs match the reference on the local simulator, gate by gate`` () : Task =
        task {
            let problem = case "D2Q4 plume, wall on x, flow along y"
            let reference = classicalReference problem |> ok

            let! run = runAsync problem 200_000 (LocalBackend.LocalBackend()) CancellationToken.None
            let run = ok run

            Assert.False(run.WholeCircuit)
            Assert.True(run.KeptShots > 0)

            let quantum = toArray run.Concentration |> ok

            let error =
                sqrt (Array.fold2 (fun acc q r -> acc + (q - r) ** 2.0) 0.0 quantum reference)
                / sqrt (reference |> Array.sumBy (fun r -> r * r))

            Assert.True(error < 0.03, $"relative L2 error {error}")
        }

    [<Fact>]
    let ``Sampled runs match the reference as one whole circuit, as on cloud hardware`` () : Task =
        task {
            let problem = case "D1Q3 plume, flow"
            let reference = classicalReference problem |> ok

            let! run = runAsync problem 1 (SamplingBackend(200_000, 11)) CancellationToken.None
            let run = ok run

            Assert.True(run.WholeCircuit)
            Assert.Equal(200_000, run.Shots)

            let quantum = toArray run.Concentration |> ok

            let error =
                sqrt (Array.fold2 (fun acc q r -> acc + (q - r) ** 2.0) 0.0 quantum reference)
                / sqrt (reference |> Array.sumBy (fun r -> r * r))

            Assert.True(error < 0.03, $"relative L2 error {error}")
        }

    [<Fact>]
    let ``A 33-qubit circuit is read from its histogram without a state of 2^33 amplitudes`` () : Task =
        task {
            // 2^30 cells in one axis, ω = 1, 3 steps: 30 position + 1 velocity + 2 ancillas.
            let problem =
                {
                    Lattice = D1Q2
                    AxisQubits = [| 30 |]
                    Boundaries = [| Periodic |]
                    Relaxation = 1.0
                    Velocity = [| 0.0 |]
                    Steps = 3
                    Initial = PointSource [| 1000 |]
                    AncillaReuse = false
                }

            let kept5 = key 33 [ 0; 2 ] // cell 5, velocity 0, ancillas 0
            let kept6 = key 33 [ 1; 2 ] // cell 6
            let failedFlag = key 33 [ 0; 2; 31 ] // collision ancilla read 1
            let otherVelocity = key 33 [ 0; 30 ] // velocity register 1

            let backend =
                HistogramBackend(fun _ ->
                    Map.ofList [ kept5, 64; kept6, 16; failedFlag, 15; otherVelocity, 5 ])

            let! run = runAsync problem 1 backend CancellationToken.None
            let run = ok run

            Assert.Equal<int list>([ 33 ], backend.Widths)
            Assert.True(run.WholeCircuit)
            Assert.Equal(100, run.Shots)
            Assert.Equal(80, run.KeptShots)
            // ρ ∝ √counts: √64 : √16 = 2 : 1, scaled to mass 1.
            Assert.Equal(2.0 / 3.0, densityAt [| 5 |] run.Concentration, 12)
            Assert.Equal(1.0 / 3.0, densityAt [| 6 |] run.Concentration, 12)
            Assert.True(Result.isError (classicalReference problem))
        }

    [<Fact>]
    let ``The real cloud backend classes get the whole circuit as one job`` () : Task =
        task {
            use http = new System.Net.Http.HttpClient(Timeout = TimeSpan.FromSeconds 30.0)

            let url =
                "https://example.invalid/subscriptions/x/resourceGroups/y/providers/Microsoft.Quantum/workspaces/z"

            for name, backend in
                [
                    "Rigetti", CloudBackends.CloudBackendFactory.createRigetti http url "rigetti.sim.qvm" 100
                    "IonQ", CloudBackends.CloudBackendFactory.createIonQ http url "ionq.simulator" 100
                ] do
                let! result = runAsync (case "D1Q2 point, periodic, ω = 1") 100 backend CancellationToken.None

                match result with
                | Ok _ -> Assert.Fail($"{name}: a job to an unreachable workspace cannot succeed")
                | Error e ->
                    Assert.False(
                        UnifiedBackend.isIncrementalUnsupported e,
                        $"{name}: stopped at incremental application instead of submitting: {e.Message}"
                    )

                    Assert.False(
                        (match e with
                         | QuantumError.ValidationError _ -> true
                         | _ -> false),
                        $"{name}: refused before submission: {e.Message}"
                    )
        }

    [<Fact>]
    let ``A circuit wider than the backend runs is refused before anything is submitted`` () : Task =
        task {
            let stub = CapacityStubBackend("stub-6", Some 6)
            let! result = runAsync (case "D1Q2 point, periodic, ω = 1") 100 stub CancellationToken.None

            match result with
            | Ok _ -> Assert.Fail("7 qubits on a 6-qubit backend must be refused")
            | Error e ->
                Assert.Contains("needs 7 qubits", e.Message)
                Assert.Equal(0, stub.Requests)
        }

    [<Fact>]
    let ``Problems outside the positivity limits are refused`` () =
        let valid = case "D1Q2 plume, flow, ω < 1"

        let refused (problem: Problem) (field: string) =
            match circuit problem with
            | Ok _ -> Assert.Fail($"expected a refusal on {field}")
            | Error(QuantumError.ValidationError(f, _)) -> Assert.Equal(field, f)
            | Error e -> Assert.Fail($"expected a validation error, got {e.Message}")

        refused { valid with Relaxation = 1.2 } "Relaxation"
        refused { valid with Velocity = [| 1.5 |] } "Velocity"
        refused { valid with Boundaries = [| NoFlux |] } "Boundaries"
        refused { valid with Steps = 0 } "Steps"
        refused { valid with Initial = Profiles [| Array.zeroCreate 8 |] } "Initial"
        refused { valid with Initial = PointSource [| 8 |] } "Initial"

    [<Fact>]
    let ``Centroid and spread use the short way round on a periodic axis`` () =
        let field =
            {
                Shape = [| 8 |]
                Boundaries = [| Periodic |]
                Density = Map.ofList [ 7L, 1.0; 0L, 1.0 ]
                Mass = 2.0
            }

        let centre = centroid 0 field
        Assert.True(abs (centre - 7.5) < 1e-9, $"centroid {centre}")
        Assert.Equal(0.5, spread 0 field, 9)

    // ========================================================================
    // ANCILLA REUSE
    // ========================================================================

    [<Theory>]
    [<MemberData(nameof caseNames)>]
    let ``With ancilla reuse a run that passes every collision holds the classical density`` (name: string) =
        let problem = { case name with AncillaReuse = true }
        let quantum = acceptedDensity problem
        let reference = classicalReference problem |> ok
        let worst = Array.map2 (fun q r -> abs (q - r)) quantum reference |> Array.max
        Assert.True(worst < 1e-12, $"{name}: largest difference {worst}")

    [<Fact>]
    let ``Ancilla reuse keeps the width logarithmic in the number of steps`` () =
        // 2^30 cells, ω = 1, 2000 steps: 30 position + 1 velocity + 1 ancilla + 11 counter.
        let problem =
            {
                Lattice = D1Q2
                AxisQubits = [| 30 |]
                Boundaries = [| Periodic |]
                Relaxation = 1.0
                Velocity = [| 0.0 |]
                Steps = 2000
                Initial = PointSource [| 7 |]
                AncillaReuse = true
            }

        let reused = estimate problem |> ok
        let fresh = estimate { problem with AncillaReuse = false } |> ok
        Assert.Equal(43, reused.Qubits)
        Assert.Equal(11, reused.CounterQubits)
        Assert.Equal(1999L, reused.Resets)
        Assert.Equal(1, reused.AncillaQubits)
        Assert.Equal(30 + 1 + 1999, fresh.Qubits)
        Assert.Equal(0L, fresh.Resets)

    [<Fact>]
    let ``With ancilla reuse the local simulator runs trajectories and matches the reference`` () : Task =
        task {
            let problem = { case "D2Q4 plume, wall on x, flow along y" with AncillaReuse = true }
            let reference = classicalReference problem |> ok
            let! run = runAsync problem 200_000 (LocalBackend.LocalBackend()) CancellationToken.None
            let run = ok run

            Assert.False(run.WholeCircuit)
            Assert.True(run.Trajectories >= 1)
            Assert.Equal((estimate problem |> ok).Qubits, run.Qubits)

            let quantum = toArray run.Concentration |> ok

            let error =
                sqrt (Array.fold2 (fun acc q r -> acc + (q - r) ** 2.0) 0.0 quantum reference)
                / sqrt (reference |> Array.sumBy (fun r -> r * r))

            Assert.True(error < 0.03, $"relative L2 error {error}")
        }

    [<Fact>]
    let ``With ancilla reuse on hardware every shot is its own trajectory and the kept fraction is the post-selection probability`` () : Task =
        task {
            let fresh = case "D1Q2 point, periodic, ω = 1"
            let problem = { fresh with AncillaReuse = true }
            let _, exactKept = exactRun fresh
            let shots = 4000

            let! run = runAsync problem 1 (PerShotBackend(shots, 5)) CancellationToken.None
            let run = ok run

            Assert.True(run.WholeCircuit)
            Assert.Equal(shots, run.Shots)
            let sigma = sqrt (exactKept * (1.0 - exactKept) / float shots)

            Assert.True(
                abs (run.SuccessProbability - exactKept) < 4.0 * sigma,
                $"kept fraction {run.SuccessProbability}, post-selection probability {exactKept}"
            )

            let reference = classicalReference problem |> ok
            let quantum = toArray run.Concentration |> ok

            let error =
                sqrt (Array.fold2 (fun acc q r -> acc + (q - r) ** 2.0) 0.0 quantum reference)
                / sqrt (reference |> Array.sumBy (fun r -> r * r))

            Assert.True(error < 0.1, $"relative L2 error {error}")
        }

    [<Fact>]
    let ``A reused-ancilla circuit reaches the OpenQASM targets with its resets`` () =
        let problem = { case "D1Q2 plume, flow, ω < 1" with AncillaReuse = true }
        let circuit = circuit problem |> ok

        for target in [ "quantinuum"; "atom"; "iqm" ] do
            let qasm =
                circuit
                |> GateTranspiler.transpileForBackendFully target
                |> OpenQasmExport.export

            Assert.Equal(6, Text.RegularExpressions.Regex.Matches(qasm, @"reset q\[").Count)

    // ========================================================================
    // LIMITS, CANCELLATION AND STATISTICS
    // ========================================================================

    [<Fact>]
    let ``A 30-qubit no-flux axis is refused: mirrored it would need 31`` () =
        let problem =
            { case "D1Q2 point, walls" with
                AxisQubits = [| 30 |]
                Initial = PointSource [| 5 |]
            }

        match validate problem with
        | Error(QuantumError.ValidationError("AxisQubits", _)) -> ()
        | other -> Assert.Fail($"expected an AxisQubits refusal, got %A{other}")

        Assert.True(Result.isOk (validate { problem with AxisQubits = [| 29 |] }))

    [<Fact>]
    let ``A dense field wider than the preparation limit is refused before any gate is built`` () =
        let problem =
            { case "D2Q5 field, flow" with
                AxisQubits = [| 11; 10 |]
                Initial = Field(Array.create (1 <<< 21) 1.0)
            }

        match circuit problem with
        | Error(QuantumError.ValidationError("Initial", reason)) -> Assert.Contains("O(cells)", reason)
        | other -> Assert.Fail($"expected an Initial refusal, got %A{other}")

    [<Fact>]
    let ``Estimating the most steps allowed counts gates without building the circuit`` () =
        let problem =
            {
                Lattice = D1Q2
                AxisQubits = [| 1 |]
                Boundaries = [| Periodic |]
                Relaxation = 1.0
                Velocity = [| 0.0 |]
                Steps = MaxSteps
                Initial = PointSource [| 0 |]
                AncillaReuse = true
            }

        let e = estimate problem |> ok
        Assert.Equal(int64 (MaxSteps - 1), e.Resets)
        // 2^29 − 1 collisions, at most one failure each: a 29-bit counter.
        Assert.Equal(29, e.CounterQubits)
        Assert.True(e.Gates > int64 Int32.MaxValue, $"gates {e.Gates}")
        Assert.True(Result.isError (validate { problem with Steps = MaxSteps + 1 }))

    [<Fact>]
    let ``A cancelled run stops before simulating`` () : Task =
        task {
            use cancelled = new CancellationTokenSource()
            cancelled.Cancel()
            let problem = { case "D1Q2 plume, flow, ω < 1" with AncillaReuse = true }

            let! _ =
                Assert.ThrowsAnyAsync<OperationCanceledException>(fun () ->
                    runAsync problem 10_000 (LocalBackend.LocalBackend()) cancelled.Token :> Task)

            ()
        }

    [<Fact>]
    let ``With ancilla reuse on the simulator the success probability is an unbiased estimate`` () : Task =
        task {
            let fresh =
                { case "D1Q2 plume, flow, ω < 1" with
                    Velocity = [| 0.2 |]
                }

            let _, exactKept = exactRun fresh
            let problem = { fresh with AncillaReuse = true }
            let runs = 300

            let! estimates =
                Task.WhenAll(
                    Array.init runs (fun _ ->
                        task {
                            let! run = runAsync problem 4000 (LocalBackend.LocalBackend()) CancellationToken.None
                            return (ok run).SuccessProbability
                        })
                )

            let mean = Array.average estimates
            let sd = sqrt (estimates |> Array.averageBy (fun x -> (x - mean) ** 2.0))
            let standardError = sd / sqrt (float runs)

            Assert.True(
                abs (mean - exactKept) < 4.0 * standardError,
                $"mean {mean}, exact {exactKept}, standard error {standardError}"
            )
        }

    let flowCases: obj[] seq =
        seq {
            for lattice in [ D1Q2; D1Q3; D2Q4; D2Q5; D3Q6; D3Q7 ] do
                for omega in [ 1.0; 0.8 ] do
                    yield [| box lattice; box omega |]
        }

    [<Theory>]
    [<MemberData(nameof flowCases)>]
    let ``A point source drifts at u and spreads at the stated diffusivity along the flow`` (lattice: Lattice) (omega: float) =
        let dims = (latticeModel lattice).Dimensions
        let steps = 64

        let problem =
            {
                Lattice = lattice
                AxisQubits = Array.init dims (fun d -> if d = 0 then 8 else 1)
                Boundaries = Array.create dims Periodic
                Relaxation = omega
                Velocity = Array.init dims (fun d -> if d = 0 then 0.3 else 0.0)
                Steps = steps
                Initial = PointSource(Array.init dims (fun d -> if d = 0 then 64 else 0))
                AncillaReuse = false
            }

        let density = classicalReference problem |> ok
        // Marginal along the flow axis: index x₀ + 256·(…).
        let along = Array.init 256 (fun x -> Seq.sum (seq { for rest in 0 .. density.Length / 256 - 1 -> density[x + 256 * rest] }))
        let mean = along |> Array.mapi (fun x rho -> float x * rho) |> Array.sum
        let variance = along |> Array.mapi (fun x rho -> (float x - mean) ** 2.0 * rho) |> Array.sum

        Assert.Equal(64.0 + 0.3 * float steps, mean, 9)
        // Exact at ω = 1; below it the start-up of the non-equilibrium part costs under 1%.
        Assert.InRange(variance / (2.0 * diffusivity problem * float steps), 0.99, 1.0 + 1e-9)

    [<Fact>]
    let ``Equilibrium populations sum to 1 and carry the flow`` () =
        for lattice, velocity in
            [ D1Q2, [| 0.6 |]; D1Q3, [| -0.4 |]; D2Q4, [| 0.3; -0.2 |]; D2Q5, [| 0.2; 0.3 |]; D3Q6, [| 0.2; 0.1; -0.1 |]; D3Q7, [| 0.1; 0.2; 0.3 |] ] do
            let model = latticeModel lattice
            let a = equilibrium lattice velocity
            Assert.True(isRealisable lattice velocity, $"{lattice}")
            Assert.Equal(1.0, Array.sum a, 12)

            for d in 0 .. model.Dimensions - 1 do
                let first = Array.fold2 (fun acc ai (c: int[]) -> acc + ai * float c[d]) 0.0 a model.Velocities
                let second = Array.fold2 (fun acc ai (c: int[]) -> acc + ai * float (c[d] * c[d])) 0.0 a model.Velocities
                Assert.Equal(velocity[d], first, 12)
                Assert.Equal(diffusionSpeedSquared lattice velocity + velocity[d] * velocity[d], second, 12)

    [<Fact>]
    let ``A hundred thousand failed trajectories end in an error, not a stack overflow`` () : Task =
        task {
            // 1 position + 1 velocity + 1 ancilla + 1 counter qubit; the counter is qubit 3.
            let problem =
                {
                    Lattice = D1Q2
                    AxisQubits = [| 1 |]
                    Boundaries = [| Periodic |]
                    Relaxation = 1.0
                    Velocity = [| 0.0 |]
                    Steps = 2
                    Initial = PointSource [| 0 |]
                    AncillaReuse = true
                }

            Assert.Equal(4, qubits problem |> ok)
            let backend = FailedCollisionBackend 3
            let! run = runAsync problem 100_000 backend CancellationToken.None

            match run with
            | Ok _ -> Assert.Fail "no trajectory passes on this backend"
            | Error e -> Assert.Contains("0 of 100000 trajectories", e.Message)

            Assert.Equal(100_000, backend.Runs)
        }
