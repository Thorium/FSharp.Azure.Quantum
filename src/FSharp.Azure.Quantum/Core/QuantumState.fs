namespace FSharp.Azure.Quantum.Core

open System
open System.Numerics
open FSharp.Azure.Quantum.LocalSimulator

/// Interface for topological quantum state representations
///
/// This interface allows the Topological package to provide measurement
/// and probability calculation without creating circular dependencies.
type ITopologicalSuperposition =
    /// Get the number of logical qubits
    abstract member LogicalQubits: int

    /// Measure all qubits and return bitstrings
    abstract member MeasureAll: shots: int -> int[][]

    /// Calculate probability of measuring a specific bitstring
    abstract member Probability: bitstring: int[] -> float

    /// Check if superposition is normalized
    abstract member IsNormalized: bool

    /// Get the full amplitude vector in computational basis ordering.
    ///
    /// Returns an array of length 2^n (where n = LogicalQubits) containing the
    /// complex amplitude for each computational basis state |i⟩.
    /// This enables StateVector-equivalent post-processing (e.g., HHL solution
    /// extraction, post-selection) on topological states without requiring a
    /// circular dependency on the Topological package.
    abstract member GetAmplitudeVector: unit -> Complex[]

/// Unified quantum state representation supporting multiple backend types
///
/// Design rationale:
/// - Discriminated union enables type-safe pattern matching
/// - Each case wraps a backend-specific state type
/// - Extensible: add DensityMatrix, SparseState, etc. in future
/// - Zero-cost abstraction when compiled (no vtable dispatch)
///
/// Architecture:
/// - StateVector: Gate-based quantum computing (2^n amplitudes)
/// - FusionSuperposition: Topological quantum computing (fusion trees)
/// - SparseState: Clifford simulation (stabilizer states)
/// - DensityMatrix: Mixed states, open quantum systems
///
/// Usage:
///   let state = QuantumState.StateVector (StateVector.init 3)
///   match state with
///   | QuantumState.StateVector sv -> (* gate operations *)
///   | QuantumState.FusionSuperposition fs -> (* braiding operations *)
[<RequireQualifiedAccess>]
type QuantumState =
    /// Gate-based quantum state (2^n complex amplitudes)
    ///
    /// Representation: |ψ⟩ = Σ αᵢ|i⟩ where αᵢ are complex amplitudes
    ///
    /// Used by:
    /// - LocalBackend (classical simulation)
    /// - IonQ, Rigetti (cloud quantum hardware)
    /// - Azure Quantum Resource Estimator
    ///
    /// Properties:
    /// - Memory: O(2^n) complex numbers
    /// - Single-qubit gate: O(2^n) operations
    /// - Two-qubit gate: O(2^n) operations
    /// - Exact for arbitrary unitaries
    /// - Width capped by LocalSimulator.StateVector.maxQubits (2^n amplitudes x 16 bytes,
    ///   derived from available memory)
    ///
    /// Best for:
    /// - Small circuits (n ≤ 15 qubits)
    /// - Arbitrary gate sets
    /// - Quick prototyping
    | StateVector of StateVector.StateVector

    /// Topological quantum state (superposition of fusion trees)
    ///
    /// Represents quantum state as weighted combinations of fusion outcomes.
    /// Used when backend implements topological quantum computing:
    /// - TopologicalBackend (anyonic simulation)
    ///
    /// The superposition implements ITopologicalSuperposition interface,
    /// which provides measurement and probability calculation methods.
    /// The actual type is TopologicalOperations.Superposition from the Topological package.
    | FusionSuperposition of superposition: ITopologicalSuperposition

    /// Sparse quantum state (non-zero amplitudes only)
    ///
    /// Representation: Map<basisIndex, amplitude> + metadata
    ///
    /// Used by:
    /// - Clifford simulation (stabilizer formalism)
    /// - Sparse Hamiltonian simulation
    ///
    /// Properties:
    /// - Memory: O(k) where k = number of non-zero amplitudes
    /// - Clifford gates: Polynomial time (Gottesman-Knill)
    /// - Non-Clifford gates: May expand to dense representation
    /// - Exact for stabilizer states
    ///
    /// Best for:
    /// - Clifford-only circuits (exponential speedup!)
    /// - Large sparse states
    /// - Stabilizer simulation
    ///
    /// Status: Read/analysis operations supported (numQubits, measure, probability,
    /// isNormalized, toString). Conversion to/from StateVector available via
    /// QuantumStateConversion. Gate application and backend initialization not yet
    /// available -- states can be constructed directly or via conversion.
    | SparseState of amplitudes: Map<int, Complex> * numQubits: int

    /// Density matrix (mixed quantum states)
    ///
    /// Representation: ρ = Σ pᵢ |ψᵢ⟩⟨ψᵢ| (2^n × 2^n matrix)
    ///
    /// Used by:
    /// - Noisy quantum simulation
    /// - Open quantum systems
    /// - Decoherence modeling
    ///
    /// Properties:
    /// - Memory: O(4^n) complex numbers (2^n × 2^n matrix)
    /// - Gate application: O(4^n) operations
    /// - Supports mixed states (classical uncertainty)
    /// - Supports decoherence channels
    ///
    /// Best for:
    /// - Noisy circuit simulation
    /// - Quantum error correction studies
    /// - Realistic hardware modeling
    ///
    /// Status: Read/analysis operations supported (numQubits, measure, probability,
    /// isNormalized, toString). Gate application and backend initialization not yet
    /// available -- states can be constructed directly.
    | DensityMatrix of matrix: Complex[,] * numQubits: int

    /// Ising model state (quantum annealing / D-Wave)
    ///
    /// Representation: Collection of spin samples s ∈ {-1, +1}^n with energies
    ///
    /// Used by:
    /// - D-Wave quantum annealers (Advantage, 2000Q)
    /// - Quantum annealing simulation
    /// - Optimization problems (QUBO, MaxCut, TSP, etc.)
    ///
    /// Properties:
    /// - NOT a gate-based quantum state (different computational model!)
    /// - Represents SAMPLES from quantum annealing process
    /// - Each sample is a classical configuration + energy + metadata
    /// - No quantum superposition (collapsed to classical samples)
    ///
    /// Architecture:
    /// - IsingProblem: Problem specification (h, J coefficients)
    /// - DWaveSolution list: Samples from annealing runs
    /// - Each solution: spins, energy, occurrences, chain breaks
    ///
    /// Best for:
    /// - Combinatorial optimization (TSP, MaxCut, scheduling)
    /// - Problems naturally expressed as QUBO/Ising
    /// - Large problem sizes (5000+ variables on Advantage)
    ///
    /// NOT suitable for:
    /// - Gate-based quantum algorithms (Shor, Grover, QFT)
    /// - Quantum state tomography
    /// - Quantum simulation requiring superposition
    ///
    /// Example:
    ///   // From D-Wave annealing result
    ///   let isingState = QuantumState.IsingSamples (isingProblem, dwaveSolutions)
    ///
    ///   // Get best solution
    ///   match isingState with
    ///   | QuantumState.IsingSamples (problem, solutions) ->
    ///       let best = solutions |> List.minBy (fun s -> s.Energy)
    ///       printfn "Best energy: %f" best.Energy
    | IsingSamples of problem: obj * solutions: obj // Using obj to avoid circular dependency with DWaveTypes

    /// Measurement histogram (sampled results from cloud quantum hardware)
    ///
    /// Representation: Map<bitstring, count> where bitstring.[q] = qubit q
    /// ('0'/'1' chars, leftmost char = qubit 0) + explicit qubit count.
    ///
    /// This is the NATIVE result format of wide cloud devices (Rigetti Ankaa
    /// ~84q, IBM 127q+, QuEra 256 atoms): with `shots` samples the histogram
    /// holds at most `shots` entries REGARDLESS of qubit count, so it has no
    /// width limit — unlike StateVector (2^n amplitudes, capped by available memory) or
    /// SparseState (Int32 basis indices, ≤ 31 qubits).
    ///
    /// Properties:
    /// - Classical sample data (like IsingSamples): measurement collapses the
    ///   state, and phases are not observable from counts, so this is NOT a
    ///   reconstructable pure state
    /// - Memory: O(min(shots, distinct outcomes)) — independent of qubit count
    /// - measure: exact resampling from the recorded counts
    /// - probability: empirical count / total
    ///
    /// Best for:
    /// - Results from hardware wider than the simulators can represent
    /// - Sampling-oriented algorithms (QAOA, optimization, VQE estimation)
    | MeasurementHistogram of histogram: Map<string, int> * numQubits: int

/// Metadata about quantum state representation type
///
/// Used to determine optimal backend and operations.
[<Struct>]
type QuantumStateType =
    /// Gate-based representation (StateVector)
    | GateBased

    /// Topological representation (FusionSuperposition)
    | TopologicalBraiding

    /// Sparse representation (SparseState)
    | Sparse

    /// Mixed state representation (DensityMatrix)
    | Mixed

    /// Quantum annealing representation (IsingSamples)
    | Annealing

    /// Sampled measurement results (MeasurementHistogram)
    | Sampled

/// Error types for quantum state operations
type QuantumStateError =
    /// Conversion between state types failed
    | ConversionError of source: QuantumStateType * target: QuantumStateType * reason: string

    /// Unsupported operation for this state type
    | UnsupportedOperation of operation: string * stateType: QuantumStateType

    /// Invalid state (e.g., non-normalized, inconsistent dimensions)
    | InvalidState of reason: string

    /// Feature not yet implemented
    | NotImplemented of feature: string

    member this.Message =
        match this with
        | ConversionError(src, tgt, reason) -> $"Cannot convert {src} to {tgt}: {reason}"
        | UnsupportedOperation(op, stateType) -> $"Operation '{op}' not supported for {stateType} states"
        | InvalidState reason -> $"Invalid quantum state: {reason}"
        | NotImplemented feature -> $"Feature not yet implemented: {feature}"

/// Operations on unified quantum states
module QuantumState =

    /// Convert obj containing F# list or IList to a uniform sequence
    let private objToSeq (obj: obj) : obj seq =
        match obj with
        | :? System.Collections.IEnumerable as enumerable -> Seq.cast<obj> enumerable
        | _ -> Seq.empty

    /// Convert bitstring to basis index. bitstring.[q] = bit of qubit q and
    /// basis indices use qubit q = bit q (the StateVector/Measurement convention),
    /// so this must fold LSB-first — an MSB-first fold silently bit-reverses the
    /// index and reads the probability of the wrong basis state.
    let private bitstringToIndex (bitstring: int[]) : int =
        bitstring |> Array.mapi (fun q bit -> bit <<< q) |> Array.sum

    /// Sample index from probability distribution using cumulative sampling
    let private sampleFromDistribution (rng: Random) (probabilities: (int * float)[]) (totalProb: float) : int =
        let r = rng.NextDouble() * totalProb

        probabilities
        |> Array.scan (fun (_, cumul) (idx, prob) -> (idx, cumul + prob)) (0, 0.0)
        |> Array.tail
        |> Array.tryFind (fun (_, cumul) -> cumul >= r)
        |> Option.map fst
        |> Option.defaultWith (fun () -> fst probabilities.[probabilities.Length - 1])

    // ------------------------------------------------------------------------
    // Recorded counts (results of whole-circuit jobs)
    // ------------------------------------------------------------------------

    /// Counts recorded by the job a state was built from, keyed by the state object itself.
    ///
    /// A cloud backend returns its histogram as a phase-less state (amplitudes √(count/shots)),
    /// which on its own looks exactly like a simulator's state. Sampling it again draws fresh
    /// outcomes from a classical pseudo-random generator — outcomes the device never measured,
    /// and as many of them as the caller asks for, whatever the job's shot count. Keeping the
    /// recorded counts next to the state lets `measure` hand back the shots the device
    /// actually took. Weak keys: the counts live exactly as long as the state does.
    let private recordedCountsTable =
        System.Runtime.CompilerServices.ConditionalWeakTable<QuantumState, Map<string, int>>()

    /// Attach the counts a whole-circuit job measured to the state built from them, and return
    /// that state. Keys use the QuantumState convention: character q = qubit q.
    ///
    /// Backends that return measured frequencies (cloud hardware and cloud simulators) call
    /// this, so every consumer of the state measures the recorded shots rather than new ones.
    let withRecordedCounts (counts: Map<string, int>) (state: QuantumState) : QuantumState =
        recordedCountsTable.AddOrUpdate(state, counts)
        state

    /// The counts a job recorded for this state (character q = qubit q): those attached with
    /// `withRecordedCounts`, or the histogram of a MeasurementHistogram. None for a state that
    /// was computed rather than measured (simulator states), whose outcomes are sampled freshly.
    let tryRecordedCounts (state: QuantumState) : Map<string, int> option =
        match state with
        | QuantumState.MeasurementHistogram(histogram, _) -> Some histogram
        | _ ->
            match recordedCountsTable.TryGetValue state with
            | true, counts -> Some counts
            | _ -> None

    /// Number of shots a job recorded for this state; None for a computed state.
    let recordedShotCount (state: QuantumState) : int option =
        tryRecordedCounts state
        |> Option.map (Map.fold (fun acc _ count -> acc + max 0 count) 0)

    /// Every recorded shot exactly once, in random order (a device reports counts, not the
    /// order it measured in); None for a computed state. Each element is one bit per qubit.
    let recordedShots (state: QuantumState) : int[][] option =
        tryRecordedCounts state
        |> Option.map (fun counts ->
            let n =
                match state with
                | QuantumState.StateVector sv -> StateVector.numQubits sv
                | QuantumState.SparseState(_, n)
                | QuantumState.DensityMatrix(_, n)
                | QuantumState.MeasurementHistogram(_, n) -> n
                | QuantumState.FusionSuperposition s -> s.LogicalQubits
                | QuantumState.IsingSamples _ -> counts |> Map.fold (fun acc key _ -> max acc key.Length) 0

            let shots =
                counts
                |> Map.toArray
                |> Array.collect (fun (key, count) ->
                    Array.init (max 0 count) (fun _ ->
                        Array.init n (fun q -> if q < key.Length && key.[q] = '1' then 1 else 0)))

            // Shuffled with a seed drawn from the counts themselves, so a given job result
            // always yields its shots in the same order (reproducible runs against a seeded
            // simulator) rather than an order taken from process-wide randomness.
            let seed =
                counts
                |> Map.fold
                    (fun acc (key: string) count ->
                        let keyHash = key |> Seq.fold (fun h c -> h * 31 + int c) 17
                        acc * 31 + keyHash * 7 + count)
                    0

            Random(seed).Shuffle shots
            shots)

    /// Fold over every outcome of non-zero probability without building a 2^n array:
    /// `folder acc bit p`, where `bit q` is the outcome's value of qubit q and p its
    /// probability. Recorded counts (a measured job) give count/shots and win over the
    /// amplitudes they were built from; a computed state gives |amplitude|². None for a
    /// representation without basis-state probabilities (density matrices, annealing samples).
    let foldOutcomes (folder: 'S -> (int -> int) -> float -> 'S) (seed: 'S) (state: QuantumState) : 'S option =
        let ofIndex (index: int) = fun q -> (index >>> q) &&& 1

        let ofAmplitudes (dimension: int) (amplitudeAt: int -> Complex) =
            let mutable acc = seed

            for i in 0 .. dimension - 1 do
                let a = amplitudeAt i
                let p = a.Real * a.Real + a.Imaginary * a.Imaginary

                if p > 0.0 then
                    acc <- folder acc (ofIndex i) p

            acc

        match tryRecordedCounts state with
        | Some counts ->
            let total = counts |> Map.fold (fun acc _ c -> acc + max 0 c) 0

            if total = 0 then
                Some seed
            else
                counts
                |> Map.fold
                    (fun acc (key: string) count ->
                        if count <= 0 then
                            acc
                        else
                            let bit q =
                                if q < key.Length && key.[q] = '1' then 1 else 0

                            folder acc bit (float count / float total))
                    seed
                |> Some
        | None ->
            match state with
            | QuantumState.StateVector sv ->
                Some(ofAmplitudes (StateVector.dimension sv) (fun i -> StateVector.getAmplitude i sv))
            | QuantumState.SparseState(amplitudes, _) ->
                amplitudes
                |> Map.fold
                    (fun acc index a ->
                        let p = a.Real * a.Real + a.Imaginary * a.Imaginary
                        if p > 0.0 then folder acc (ofIndex index) p else acc)
                    seed
                |> Some
            | QuantumState.FusionSuperposition superposition ->
                let amplitudes = superposition.GetAmplitudeVector()
                Some(ofAmplitudes amplitudes.Length (fun i -> amplitudes.[i]))
            | QuantumState.DensityMatrix _
            | QuantumState.IsingSamples _
            | QuantumState.MeasurementHistogram _ -> None

    /// Get number of qubits/variables in state
    ///
    /// Returns the number of logical qubits (gate-based) or variables (annealing) represented by this quantum state.
    ///
    /// Note: For topological states, this is the number of LOGICAL qubits,
    /// not the number of physical anyons (which is n+1 for Jordan-Wigner encoding).
    /// For Ising states, this is the number of spin variables.
    let numQubits (state: QuantumState) : int =
        match state with
        | QuantumState.StateVector sv -> StateVector.numQubits sv

        | QuantumState.FusionSuperposition superposition ->
            // FusionSuperposition provides logical qubit count via interface
            superposition.LogicalQubits

        | QuantumState.SparseState(_, n) -> n

        | QuantumState.DensityMatrix(_, n) -> n

        | QuantumState.IsingSamples(problem, _) ->
            // Extract numQubits from IsingProblem (stored as obj to avoid circular dependency)
            // Uses reflection to access LinearCoeffs and QuadraticCoeffs maps
            let problemType = problem.GetType()

            let linearCoeffs =
                problemType.GetProperty("LinearCoeffs").GetValue problem :?> Map<int, float>

            let quadraticCoeffs =
                problemType.GetProperty("QuadraticCoeffs").GetValue problem :?> Map<(int * int), float>

            let allIndices =
                [|
                    yield! Map.keys linearCoeffs
                    yield! Map.keys quadraticCoeffs |> Seq.collect (fun (i, j) -> [ i; j ])
                |]

            if Array.isEmpty allIndices then
                0
            else
                System.Linq.Enumerable.Max(allIndices) + 1

        | QuantumState.MeasurementHistogram(_, n) -> n

    /// Convert StateVector.StateVector to QuantumState
    ///
    /// Creates a QuantumState from a LocalSimulator StateVector.
    /// This is useful for bridging between the LocalSimulator types
    /// and the unified backend abstraction.
    ///
    /// Example:
    /// ```fsharp
    /// let stateVec = StateVector.init 3
    /// let quantumState = QuantumState.fromStateVector stateVec
    /// ```
    let fromStateVector (sv: StateVector.StateVector) : QuantumState = QuantumState.StateVector sv

    /// Get native representation type
    ///
    /// Returns which type of quantum state representation is being used.
    let stateType (state: QuantumState) : QuantumStateType =
        match state with
        | QuantumState.StateVector _ -> GateBased
        | QuantumState.FusionSuperposition _ -> TopologicalBraiding
        | QuantumState.SparseState _ -> Sparse
        | QuantumState.DensityMatrix _ -> Mixed
        | QuantumState.IsingSamples _ -> Annealing
        | QuantumState.MeasurementHistogram _ -> Sampled

    /// Check if state is pure (vs mixed)
    ///
    /// Pure states: Can be represented as |ψ⟩ (ket vector)
    /// Mixed states: Require density matrix ρ
    ///
    /// Returns:
    ///   true if state is pure (StateVector, FusionSuperposition, SparseState)
    ///   false if state is mixed (DensityMatrix)
    let isPure (state: QuantumState) : bool =
        match state with
        | QuantumState.StateVector _ -> true
        | QuantumState.FusionSuperposition _ -> true
        | QuantumState.SparseState _ -> true
        | QuantumState.DensityMatrix _ -> false
        | QuantumState.IsingSamples _ -> false // Annealing samples are classical (collapsed)
        | QuantumState.MeasurementHistogram _ -> false // Measurement samples are classical (collapsed)

    /// Get dimension of state space (2^n for n qubits).
    ///
    /// Only meaningful for states narrow enough that 2^n fits in Int32 (n ≤ 30).
    /// Wide sampled states (MeasurementHistogram from 56/84/256-qubit hardware)
    /// deliberately have no materialisable dimension — callers should work with
    /// the histogram entries instead. Throws rather than silently wrapping the
    /// shift (1 <<< 56 would "equal" 2^24 under .NET's mod-32 shift semantics).
    let dimension (state: QuantumState) : int =
        let n = numQubits state

        if n > 30 then
            invalidOp
                $"State-space dimension 2^{n} does not fit in Int32; wide states (n > 30) have no materialisable dimension — consume the state via measure/probability or its histogram entries instead."

        1 <<< n // 2^n

    /// Measure all qubits and get classical bitstrings
    ///
    /// Parameters:
    ///   state - Quantum state to measure
    ///   shots - Number of measurement samples
    ///
    /// Returns:
    ///   Array of bitstrings, each bitstring is int[] where [|b0; b1; ...|]
    ///   represents measurement outcome with bi ∈ {0, 1}
    ///
    /// Note: Measurement COLLAPSES the quantum state. For multiple measurements,
    /// this function samples from the probability distribution without collapsing
    /// (i.e., performs independent measurements on copies of the state).
    ///
    /// A state that carries recorded counts (a cloud job's result, or a MeasurementHistogram;
    /// see `tryRecordedCounts`) is NOT sampled again: the result is `shots` of its recorded
    /// shots, drawn without replacement, so every outcome returned is one the device measured.
    /// When `shots` exceeds the recorded count, all recorded shots are returned — FEWER than
    /// requested. Callers must size statistics by the returned length, not by `shots`.
    ///
    /// Annealing samples (IsingSamples) follow the same rule: the result is `shots` of the
    /// reads the annealer took, drawn without replacement, and all of them when `shots`
    /// exceeds the reads taken. A state with no reads yields no samples.
    let measure (state: QuantumState) (shots: int) : int[][] =
        let sampleFresh () =
            match state with
            | QuantumState.StateVector sv ->
                // One pass over the 2^n distribution for the whole batch, not one per shot.
                Measurement.sampleComputationalBasis (Random()) sv shots

            | QuantumState.FusionSuperposition superposition ->
                // Measure fusion outcomes and convert to computational basis
                // Delegate to the superposition's MeasureAll method (interface call)
                superposition.MeasureAll shots

            | QuantumState.SparseState(amplitudes, n) ->
                // Implement measurement for SparseState by sampling from probability distribution
                let rng = Random()

                let probabilities =
                    amplitudes
                    |> Map.toArray
                    |> Array.map (fun (idx, amp) ->
                        let prob = amp.Magnitude
                        idx, prob * prob)
                    |> Array.sortBy fst

                let totalProb = Array.sumBy snd probabilities

                let sampleOnce () =
                    let selectedIdx = sampleFromDistribution rng probabilities totalProb
                    // Sparse indices come straight from StateVector indices (QuantumStateConversion),
                    // i.e. qubit j = bit j, so decode LSB-first like the StateVector/DensityMatrix
                    // branches — an MSB-first decode would bit-reverse the results.
                    Array.init n (fun q -> (selectedIdx >>> q) &&& 1)

                Array.init shots (fun _ -> sampleOnce ())

            | QuantumState.DensityMatrix(rho, n) ->
                // Implement measurement for DensityMatrix by sampling from diagonal
                let rng = Random()
                let dim = 1 <<< n

                let probabilities = Array.init dim (fun i -> i, rho.[i, i].Real) // Diagonal elements are real and represent probabilities

                let totalProb = Array.sumBy snd probabilities

                let sampleOnce () =
                    let selectedIdx = sampleFromDistribution rng probabilities totalProb
                    // The density matrix's basis index uses qubit j = bit j (it is built through the
                    // state-vector simulator), so decode LSB-first — array.[q] = bit q — to match the
                    // StateVector branch (Measurement.measureAll). An MSB-first decode here makes
                    // noisy histograms come out bit-reversed relative to noiseless runs.
                    Array.init n (fun q -> (selectedIdx >>> q) &&& 1)

                Array.init shots (fun _ -> sampleOnce ())

            | QuantumState.IsingSamples(_, solutions) ->
                // Annealing reads are recorded samples, not a distribution to draw from: the
                // result is the reads themselves (solutions read by reflection). Drawing with
                // replacement would turn one read into any number of identical "samples".
                let n = numQubits state

                let spinToBit =
                    function
                    | -1 -> 0
                    | _ -> 1

                let spinsToBitstring (spins: Map<int, int>) =
                    Array.init n (fun i -> spins |> Map.tryFind i |> Option.map spinToBit |> Option.defaultValue 0)

                // One independent array per read (callers may mutate them).
                let reads =
                    objToSeq solutions
                    |> Seq.collect (fun sol ->
                        let solType = sol.GetType()
                        let spins = solType.GetProperty("Spins").GetValue sol :?> Map<int, int>
                        let occurrences = solType.GetProperty("NumOccurrences").GetValue sol :?> int
                        let bits = spinsToBitstring spins
                        Seq.init (max 0 occurrences) (fun _ -> Array.copy bits))
                    |> Array.ofSeq

                // An annealer reports its reads lowest energy first, so a prefix would be the
                // best reads rather than a sample of them. The shuffle is seeded from the reads:
                // one result always yields its reads in the same order.
                let seed =
                    reads
                    |> Array.fold (fun acc read -> read |> Array.fold (fun h bit -> h * 31 + bit) (acc * 17 + 1)) 0

                Random(seed).Shuffle reads

                if shots >= reads.Length then
                    reads
                else
                    Array.sub reads 0 (max 0 shots)

            | QuantumState.MeasurementHistogram(_, n) ->
                // Recorded shots are returned above; only an empty histogram reaches here.
                // Array.init (NOT Array.replicate): independent arrays, callers may mutate them.
                Array.init shots (fun _ -> Array.zeroCreate n)

        match recordedShots state with
        | Some recorded when recorded.Length > 0 ->
            if shots >= recorded.Length then
                recorded
            else
                Array.sub recorded 0 (max 0 shots)
        | _ -> sampleFresh ()

    /// Get probability of measuring specific bitstring
    ///
    /// Parameters:
    ///   bitstring - Target bitstring [|b0; b1; ...; bn-1|]
    ///   state - Quantum state
    ///
    /// Returns:
    ///   Probability ∈ [0, 1] of measuring this bitstring
    ///
    /// Example:
    ///   let bellState = (* create |00⟩ + |11⟩ *)
    ///   probability [|0;0|] bellState = 0.5
    ///   probability [|1;1|] bellState = 0.5
    ///   probability [|0;1|] bellState = 0.0
    let probability (bitstring: int[]) (state: QuantumState) : float =
        let n = numQubits state

        if bitstring.Length <> n then
            invalidArg (nameof bitstring) $"Bitstring length {bitstring.Length} does not match state qubits {n}"

        // Lazy: only index-based representations need it, and it would overflow
        // Int32 for the wide (n > 31) states that MeasurementHistogram carries.
        let index = lazy (bitstringToIndex bitstring)

        match state with
        | QuantumState.StateVector sv ->
            let amplitude = StateVector.getAmplitude index.Value sv
            let prob = amplitude.Magnitude
            prob * prob // |α|²

        | QuantumState.FusionSuperposition superposition ->
            // Probability calculation for fusion superposition
            // Delegate to the superposition's Probability method (interface call)
            superposition.Probability bitstring

        | QuantumState.SparseState(amplitudes, _) ->
            amplitudes
            |> Map.tryFind index.Value
            |> Option.map (fun amplitude ->
                let prob = amplitude.Magnitude
                prob * prob)
            |> Option.defaultValue 0.0 // Not in sparse representation → amplitude is 0

        | QuantumState.DensityMatrix(rho, _) ->
            // Probability = ⟨bitstring|ρ|bitstring⟩ = ρ[i,i]
            rho.[index.Value, index.Value].Magnitude // Already real for density matrix diagonal

        | QuantumState.IsingSamples(problem, solutions) ->
            // For annealing samples, compute empirical probability from solution occurrences
            // This is NOT a quantum probability - these are classical samples
            let solutionsArr = objToSeq solutions |> Array.ofSeq

            if Array.isEmpty solutionsArr then
                0.0
            else
                let spinToBit =
                    function
                    | -1 -> 0
                    | _ -> 1

                let spinsToBitstring spins i =
                    spins |> Map.tryFind i |> Option.map spinToBit |> Option.defaultValue 0

                let totalOcc, matchingOcc =
                    solutionsArr
                    |> Array.fold
                        (fun (total, matching) sol ->
                            let solType = sol.GetType()
                            let spins = solType.GetProperty("Spins").GetValue sol :?> Map<int, int>
                            let occ = solType.GetProperty("NumOccurrences").GetValue sol :?> int

                            // Check if this solution matches the bitstring
                            let matches =
                                bitstring
                                |> Array.mapi (fun i bit -> spinsToBitstring spins i = bit)
                                |> Array.forall id

                            total + occ, (if matches then matching + occ else matching))
                        (0, 0)

                float matchingOcc / float totalOcc

        | QuantumState.MeasurementHistogram(histogram, _) ->
            // Empirical probability from sampled counts (classical, like IsingSamples)
            let key = String(bitstring |> Array.map (fun b -> if b = 1 then '1' else '0'))
            let total = histogram |> Map.fold (fun acc _ count -> acc + max 0 count) 0

            if total = 0 then
                0.0
            else
                histogram
                |> Map.tryFind key
                |> Option.map (fun count -> float (max 0 count) / float total)
                |> Option.defaultValue 0.0

    /// Check if state is normalized (‖ψ‖ = 1)
    ///
    /// Returns true if state is properly normalized, false otherwise.
    ///
    /// Tolerance: Accepts ‖ψ‖ within [1 - ε, 1 + ε] where ε = 1e-10
    let isNormalized (state: QuantumState) : bool =
        match state with
        | QuantumState.StateVector sv ->
            // Check if state vector is normalized (∑|αᵢ|² ≈ 1)
            let n = StateVector.numQubits sv
            let dim = 1 <<< n

            // A loop, not List.sumBy over a 2ⁿ-cell index list. Same summation order.
            let mutable totalProb = 0.0

            for i in 0 .. dim - 1 do
                let magnitude = (StateVector.getAmplitude i sv).Magnitude
                totalProb <- totalProb + magnitude * magnitude

            abs (totalProb - 1.0) < 1e-10

        | QuantumState.FusionSuperposition superposition ->
            // Delegate to the superposition's IsNormalized property (interface call)
            superposition.IsNormalized

        | QuantumState.SparseState(amplitudes, _) ->
            let totalProb =
                amplitudes
                |> Map.toSeq
                |> Seq.sumBy (fun (_, amp) ->
                    let magnitude = amp.Magnitude
                    magnitude * magnitude)

            abs (totalProb - 1.0) < 1e-10

        | QuantumState.DensityMatrix(rho, n) ->
            // Trace(ρ) should be 1
            let dim = 1 <<< n
            let mutable trace = 0.0

            for i in 0 .. dim - 1 do
                trace <- trace + rho.[i, i].Magnitude

            abs (trace - 1.0) < 1e-10

        | QuantumState.IsingSamples(_, solutions) ->
            // Annealing samples are always "normalized" (they are classical samples)
            // No quantum superposition to normalize
            true

        | QuantumState.MeasurementHistogram _ ->
            // Measurement samples are classical counts; the empirical distribution
            // is normalized by construction
            true

    /// Create string representation of state (for debugging)
    ///
    /// Returns human-readable description of quantum state.
    /// For large states, truncates output.
    let toString (state: QuantumState) : string =
        let n = numQubits state
        // Lazy: `dimension` throws for wide (n > 30) states, which only the
        // narrow representations below actually use.
        let dim = lazy (dimension state)

        match state with
        | QuantumState.StateVector sv ->
            let dim = dim.Value

            if dim <= 8 then
                // Small state: Show all amplitudes
                let amplitudeStrs =
                    List.init (max 0 dim) (fun i ->
                        let amp = StateVector.getAmplitude i sv
                        let bitstring = Convert.ToString(i, 2).PadLeft(n, '0')
                        $"|{bitstring}⟩: {amp.Real:F4} + {amp.Imaginary:F4}i")
                    |> String.concat "\n  "

                $"StateVector ({n} qubits, {dim} dimensions):\n  {amplitudeStrs}"
            else
                // Large state: Just show metadata
                $"StateVector ({n} qubits, {dim} dimensions, {dim * 16}B memory)"

        | QuantumState.FusionSuperposition _ ->
            // We can't access fields from obj, so provide minimal info
            $"FusionSuperposition ({n} qubits, topological state)"

        | QuantumState.SparseState(amplitudes, _) ->
            let numNonZero = Map.count amplitudes
            // n can be up to 31 here (cloud sparse tier) where 2^n overflows the
            // Int32 `dimension`; report 2^n symbolically instead.
            $"SparseState ({n} qubits, {numNonZero}/2^{n} non-zero amplitudes)"

        | QuantumState.DensityMatrix _ ->
            let dim = dim.Value
            $"DensityMatrix ({n} qubits, {dim}×{dim} matrix, {dim * dim * 16}B memory)"

        | QuantumState.IsingSamples(_, solutions) ->
            // Show D-Wave annealing results summary
            let solutionsList = objToSeq solutions |> List.ofSeq

            if List.isEmpty solutionsList then
                $"IsingSamples ({n} variables, no solutions)"
            else
                let numSolutions = List.length solutionsList

                let totalSamples, bestEnergy =
                    solutionsList
                    |> List.fold
                        (fun (total, best) sol ->
                            let solType = sol.GetType()
                            let occ = solType.GetProperty("NumOccurrences").GetValue sol :?> int
                            let energy = solType.GetProperty("Energy").GetValue sol :?> float
                            total + occ, min best energy)
                        (0, Double.MaxValue)

                $"IsingSamples ({n} variables, {numSolutions} unique solutions, {totalSamples} samples, best energy: {bestEnergy:F4})"

        | QuantumState.MeasurementHistogram(histogram, _) ->
            // Note: deliberately avoids `dim` — 2^n overflows Int32 for the wide
            // states this case exists for (e.g. 84-qubit Rigetti, 256-atom QuEra)
            let totalSamples = histogram |> Map.fold (fun acc _ count -> acc + max 0 count) 0
            $"MeasurementHistogram ({n} qubits, {Map.count histogram} distinct outcomes, {totalSamples} samples)"
