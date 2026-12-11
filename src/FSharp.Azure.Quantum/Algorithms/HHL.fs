namespace FSharp.Azure.Quantum.Algorithms

open System
open System.Numerics
open FSharp.Azure.Quantum
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Core.BackendAbstraction
open FSharp.Azure.Quantum.LocalSimulator

/// HHL Algorithm - Unified Backend Implementation
///
/// Harrow-Hassidim-Lloyd algorithm for solving linear systems Ax = b.
/// State-based implementation using IQuantumBackend.
///
/// Algorithm Overview:
/// Given a Hermitian matrix A and vector |b⟩, finds solution |x⟩ where A|x⟩ = |b⟩.
/// Provides exponential speedup over classical methods for sparse, well-conditioned matrices.
///
/// Steps:
/// 1. State Preparation: Encode |b⟩ as quantum state
/// 2. Quantum Phase Estimation: Extract eigenvalues λᵢ of A
/// 3. Eigenvalue Inversion: Apply controlled rotations ∝ 1/λᵢ
/// 4. Inverse QPE: Uncompute eigenvalue register
/// 5. Measurement: Extract solution |x⟩
///
/// Applications:
/// - Machine learning (quantum SVM, least squares)
/// - Solving differential equations
/// - Portfolio optimization
/// - Quantum chemistry simulations
///
/// Complexity: O(log(N) s² κ² / ε) where:
/// - N = matrix dimension
/// - s = sparsity (max non-zero entries per row)
/// - κ = condition number (λ_max / λ_min)
/// - ε = precision
///
/// Educational Implementation:
/// - Diagonal matrices: simple path and (optionally) native intent on some backends.
/// - General Hermitian matrices: explicit gate lowering + backend gate transpilation.
///
/// Example:
/// ```fsharp
/// open FSharp.Azure.Quantum.Algorithms.HHL
/// open FSharp.Azure.Quantum.Backends.LocalBackend
///
/// let backend = LocalBackend() :> IQuantumBackend
///
/// // Solve: [[2,0],[0,3]] * x = [1,1]
/// // Expected: x ≈ [0.5, 0.333...]
/// match solve2x2Diagonal (2.0, 3.0) (Complex(1.0, 0.0), Complex(1.0, 0.0)) backend with
/// | Ok result ->
///     printfn "Success probability: %f" result.SuccessProbability
///     printfn "Solution found!"
/// | Error err -> printfn "Error: %A" err
/// ```
module HHL =

    open FSharp.Azure.Quantum.Algorithms.HHLTypes

    // ========================================================================
    // INTENT → PLAN → EXECUTION (ADR: intent-first algorithms)
    // ========================================================================

    [<Struct; RequireQualifiedAccess>]
    type Exactness =
        | Exact
        | Approximate of epsilon: float

    type HhlExecutionIntent =
        {
            Matrix: HermitianMatrix
            InputVector: QuantumVector
            EigenvalueQubits: int
            SolutionQubits: int
            InversionMethod: EigenvalueInversionMethod
            MinEigenvalue: float
            UsePostSelection: bool
            QpePrecision: int
            Exactness: Exactness
        }

    [<RequireQualifiedAccess>]
    type HhlPlan =
        /// Execute the semantic HHL intent natively, if supported by backend.
        | ExecuteNatively of intent: BackendAbstraction.HhlIntent * exactness: Exactness

        /// Execute via explicit lowering to operations, if supported.
        | ExecuteViaOps of ops: QuantumOperation list * exactness: Exactness

    let private toExecutionIntent (config: HHLConfig) : HhlExecutionIntent =
        {
            Matrix = config.Matrix
            InputVector = config.InputVector
            EigenvalueQubits = config.EigenvalueQubits
            SolutionQubits = config.SolutionQubits
            InversionMethod = config.InversionMethod
            MinEigenvalue = config.MinEigenvalue
            UsePostSelection = config.UsePostSelection
            QpePrecision = config.QPEPrecision
            Exactness = Exactness.Exact
        }

    /// Build the backend-facing HHL intent payload (diagonal eigenvalues). Backends that support
    /// the native AlgorithmOperation.HHL intent (LocalBackend gate simulator, TopologicalBackend)
    /// consume this directly, which is how HHL runs on both gated and topological hardware.
    let private toCoreIntent (intent: HhlExecutionIntent) : BackendAbstraction.HhlIntent =
        let diagonalEigenvalues =
            let dim = intent.Matrix.Dimension
            [| for i in 0 .. dim - 1 -> intent.Matrix.Elements[i * dim + i].Real |]

        let inversionMethod =
            match intent.InversionMethod with
            | EigenvalueInversionMethod.ExactRotation c -> HhlEigenvalueInversionMethod.ExactRotation c
            | EigenvalueInversionMethod.LinearApproximation c -> HhlEigenvalueInversionMethod.LinearApproximation c
            | EigenvalueInversionMethod.PiecewiseLinear segments ->
                HhlEigenvalueInversionMethod.PiecewiseLinear segments

        {
            EigenvalueQubits = intent.EigenvalueQubits
            SolutionQubits = intent.SolutionQubits
            DiagonalEigenvalues = diagonalEigenvalues
            InversionMethod = inversionMethod
            MinEigenvalue = intent.MinEigenvalue
        }

    // ========================================================================
    // STATE PREPARATION - Encode input vector |b⟩
    // ========================================================================

    /// <summary>
    /// Prepare quantum state from input vector |b⟩.
    /// Encodes classical vector b as quantum amplitudes.
    /// </summary>
    /// <param name="inputVector">Input vector (must be normalized)</param>
    /// <param name="totalQubits">
    /// Width of the whole register: eigenvalue qubits + solution qubits + 1 ancilla.
    /// Too small for the vector's dimension is a validation error.
    /// </param>
    /// <param name="backend">Quantum backend</param>
    /// <returns>Quantum state |b⟩ or error</returns>
    /// <remarks>
    /// Given vector b = [b₀, b₁, ..., b_{N-1}], creates state:
    /// |b⟩ = Σᵢ bᵢ|i⟩ / ||b||
    ///
    /// Vector must have dimension = 2^n for some n.
    /// </remarks>
    let private prepareInputState
        (inputVector: QuantumVector)
        (totalQubits: int)
        (backend: IQuantumBackend)
        : Result<QuantumState, QuantumError> =

        // Calculate number of qubits for input vector
        let vectorDim = inputVector.Components.Length
        let solutionQubits = int (Math.Log(float vectorDim, 2.0))

        if (1 <<< solutionQubits) <> vectorDim then
            Error(QuantumError.ValidationError("InputVector", $"dimension must be power of 2, got {vectorDim}"))
        else
            let eigenvalueQubits = totalQubits - solutionQubits - 1

            if eigenvalueQubits < 0 then
                Error(
                    QuantumError.ValidationError(
                        "totalQubits",
                        $"totalQubits too small for vector dimension: {totalQubits}"
                    )
                )
            elif totalQubits > StateVector.maxQubits then
                // The incremental route starts from a dense state of 2^totalQubits amplitudes.
                Error(
                    QuantumError.ValidationError(
                        "totalQubits",
                        $"{totalQubits} qubits do not fit a state vector here (at most {StateVector.maxQubits}); a whole-circuit backend runs wider HHL circuits"
                    )
                )
            else
                // Create full state with all qubits (eigenvalue register + solution register + ancilla)
                let fullDimension = 1 <<< totalQubits
                let amplitudes = Array.create fullDimension Complex.Zero

                // Expected qubit layout (little-endian basis index):
                //   [0 .. eigenvalueQubits-1] = eigenvalue register (LSBs)
                //   [eigenvalueQubits .. eigenvalueQubits+solutionQubits-1] = solution register
                //   [eigenvalueQubits+solutionQubits] = ancilla
                //
                // Place |b⟩ into the solution register while keeping eigenvalue=0 and ancilla=0.
                for i in 0 .. vectorDim - 1 do
                    let basisIndex = i <<< eigenvalueQubits
                    amplitudes[basisIndex] <- inputVector.Components[i]

                // Normalize (inputVector is already normalized, but keep this robust)
                let norm =
                    sqrt (amplitudes |> Array.sumBy (fun a -> (a * Complex.Conjugate(a)).Real))

                let normalizedAmplitudes =
                    if norm > 1e-10 then
                        amplitudes |> Array.map (fun a -> a / norm)
                    else
                        amplitudes

                let stateVector = StateVector.create normalizedAmplitudes
                Ok(QuantumState.StateVector stateVector)

    // ========================================================================
    // POST-SELECTION - Filter successful measurements
    // ========================================================================

    // ========================================================================
    // POST-SELECTION - Filter successful measurements
    // ========================================================================

    /// <summary>
    /// Apply post-selection: Keep only states where ancilla = |1⟩.
    /// Post-selection increases accuracy but decreases success probability.
    /// </summary>
    /// <param name="ancillaQubit">Index of ancilla qubit</param>
    /// <param name="state">Quantum state after eigenvalue inversion</param>
    /// <returns>Post-selected state (normalized) or error</returns>
    /// <remarks>
    /// Success probability ∝ 1/κ² where κ is condition number.
    /// This function projects onto the subspace where ancilla = |1⟩ and renormalizes.
    /// </remarks>
    let private postSelectAncilla (ancillaQubit: int) (state: QuantumState) : Result<QuantumState, QuantumError> =

        match state with
        | QuantumState.StateVector stateVec ->
            let dimension = StateVector.dimension stateVec
            let ancillaMask = 1 <<< ancillaQubit

            // Project onto ancilla |1⟩ subspace
            let newAmplitudes =
                Array.init dimension (fun i ->
                    let ancillaIs1 = (i &&& ancillaMask) <> 0

                    if ancillaIs1 then
                        StateVector.getAmplitude i stateVec
                    else
                        Complex.Zero)

            // Renormalize
            let norm = newAmplitudes |> Array.sumBy (fun c -> c.Magnitude * c.Magnitude) |> sqrt

            if norm < 1e-10 then
                Error(QuantumError.Other "Post-selection failed: ancilla never measured as |1⟩")
            else
                let normalized = newAmplitudes |> Array.map (fun c -> c / norm)
                let newStateVec = StateVector.create normalized
                Ok(QuantumState.StateVector newStateVec)

        | QuantumState.FusionSuperposition fs ->
            let amplitudeVec = fs.GetAmplitudeVector()
            let dimension = amplitudeVec.Length
            let ancillaMask = 1 <<< ancillaQubit

            let newAmplitudes =
                Array.init dimension (fun i ->
                    let ancillaIs1 = (i &&& ancillaMask) <> 0
                    if ancillaIs1 then amplitudeVec.[i] else Complex.Zero)

            let norm = newAmplitudes |> Array.sumBy (fun c -> c.Magnitude * c.Magnitude) |> sqrt

            if norm < 1e-10 then
                Error(QuantumError.Other "Post-selection failed: ancilla never measured as |1⟩")
            else
                let normalized = newAmplitudes |> Array.map (fun c -> c / norm)
                let newStateVec = StateVector.create normalized
                Ok(QuantumState.StateVector newStateVec)

        | _ -> Error(QuantumError.Other "Post-selection only supported for StateVector representation")

    /// <summary>
    /// Calculate success probability (probability of ancilla = |1⟩).
    /// </summary>
    /// <param name="ancillaQubit">Index of ancilla qubit</param>
    /// <param name="state">Quantum state</param>
    /// <returns>Probability that ancilla qubit is |1⟩</returns>
    /// <remarks>
    /// This is the measured probability Σ|αᵢ|² over basis states with the ancilla set,
    /// with no correction applied. The theoretical bound P_success ≥ 1/κ² depends on the
    /// condition number κ; the actual value depends on the input's overlap with the
    /// eigenvectors, which is what this measures.
    /// </remarks>
    let private calculateSuccessProbability (ancillaQubit: int) (state: QuantumState) : float =

        // A loop over the basis indices, not a 2ⁿ-cell F# list of them: at 28 qubits
        // that list alone is several GB. Same summation order.
        let ancillaProbability (dimension: int) (amplitudeAt: int -> Complex) =
            let ancillaMask = 1 <<< ancillaQubit
            let mutable measuredProb = 0.0

            for i in 0 .. dimension - 1 do
                if (i &&& ancillaMask) <> 0 then
                    let amp = amplitudeAt i
                    measuredProb <- measuredProb + amp.Magnitude * amp.Magnitude

            measuredProb

        // Report the genuine measured success probability P(ancilla = |1⟩).
        match state with
        | QuantumState.StateVector stateVec ->
            ancillaProbability (StateVector.dimension stateVec) (fun i -> StateVector.getAmplitude i stateVec)

        | QuantumState.FusionSuperposition fs ->
            let amplitudeVec = fs.GetAmplitudeVector()
            ancillaProbability amplitudeVec.Length (fun i -> amplitudeVec.[i])

        | _ -> 0.0 // Unknown for other representations

    // ========================================================================
    // EIGENVALUE EXTRACTION - For result analysis
    // ========================================================================

    /// <summary>
    /// Extract estimated eigenvalues from QPE results.
    /// After QPE, eigenvalue register contains binary representation of λ/λ_max.
    /// </summary>
    /// <param name="eigenvalueQubits">Number of qubits in eigenvalue register</param>
    /// <param name="state">Quantum state after QPE</param>
    /// <returns>Array of estimated eigenvalues</returns>
    let private extractEigenvalues (eigenvalueQubits: int) (state: QuantumState) : float[] =

        match state with
        | QuantumState.StateVector stateVec ->
            let eigenvalueRegisterSize = 1 <<< eigenvalueQubits
            let dimension = StateVector.dimension stateVec

            // Count probability of each eigenvalue index
            let eigenvalueCounts = Array.create eigenvalueRegisterSize 0.0

            for i in 0 .. dimension - 1 do
                let eigenvalueIndex = i &&& (eigenvalueRegisterSize - 1)
                let amp = StateVector.getAmplitude i stateVec
                eigenvalueCounts[eigenvalueIndex] <- eigenvalueCounts[eigenvalueIndex] + (amp.Magnitude * amp.Magnitude)

            // Convert to actual eigenvalues (normalize to [0, 1] range)
            eigenvalueCounts
            |> Array.mapi (fun idx prob ->
                if prob > 1e-6 then
                    float idx / float eigenvalueRegisterSize
                else
                    0.0)
            |> Array.filter (fun lambda -> lambda > 0.0)

        | QuantumState.FusionSuperposition fs ->
            let amplitudeVec = fs.GetAmplitudeVector()
            let dimension = amplitudeVec.Length
            let eigenvalueRegisterSize = 1 <<< eigenvalueQubits

            let eigenvalueCounts = Array.create eigenvalueRegisterSize 0.0

            for i in 0 .. dimension - 1 do
                let eigenvalueIndex = i &&& (eigenvalueRegisterSize - 1)
                let amp = amplitudeVec.[i]
                eigenvalueCounts[eigenvalueIndex] <- eigenvalueCounts[eigenvalueIndex] + (amp.Magnitude * amp.Magnitude)

            eigenvalueCounts
            |> Array.mapi (fun idx prob ->
                if prob > 1e-6 then
                    float idx / float eigenvalueRegisterSize
                else
                    0.0)
            |> Array.filter (fun lambda -> lambda > 0.0)

        | _ -> [||] // Unknown for other representations

    /// <summary>
    /// Extract solution amplitudes from final quantum state.
    ///
    /// Interprets the solution as amplitudes on the solution register when:
    /// - eigenvalue register is |0...0⟩ (after uncomputation)
    /// - ancilla is |1⟩ (successful HHL branch)
    /// </summary>
    let private extractSolutionAmplitudes
        (eigenvalueQubits: int)
        (solutionQubits: int)
        (ancillaQubit: int)
        (state: QuantumState)
        : Map<int, Complex> option =
        match state with
        | QuantumState.StateVector stateVec ->
            let solutionDim = 1 <<< solutionQubits
            let ancillaMask = 1 <<< ancillaQubit

            let amplitudes =
                [ 0 .. solutionDim - 1 ]
                |> List.choose (fun i ->
                    let basisIndex = (i <<< eigenvalueQubits) ||| ancillaMask
                    let amp = StateVector.getAmplitude basisIndex stateVec
                    if amp.Magnitude > 1e-10 then Some(i, amp) else None)
                |> Map.ofList

            if Map.isEmpty amplitudes then None else Some amplitudes

        | QuantumState.FusionSuperposition fs ->
            let amplitudeVec = fs.GetAmplitudeVector()
            let solutionDim = 1 <<< solutionQubits
            let ancillaMask = 1 <<< ancillaQubit

            let amplitudes =
                [ 0 .. solutionDim - 1 ]
                |> List.choose (fun i ->
                    let basisIndex = (i <<< eigenvalueQubits) ||| ancillaMask
                    let amp = amplitudeVec.[basisIndex]
                    if amp.Magnitude > 1e-10 then Some(i, amp) else None)
                |> Map.ofList

            if Map.isEmpty amplitudes then None else Some amplitudes

        | _ -> None

    // ========================================================================
    // HHL MAIN ALGORITHM
    // ========================================================================

    /// Most eigenvalue qubits for a non-diagonal matrix: its eigenvalue inversion is a rotation
    /// multiplexed over all 2^k eigenvalue bins, so k qubits cost 2^k rotation groups (a
    /// diagonal matrix inverts without the eigenvalue register).
    [<Literal>]
    let MaxEigenvalueQubits = 20

    let private validateIntent (intent: HhlExecutionIntent) : Result<float[] * float * float * float, QuantumError> =
        if not intent.Matrix.IsDiagonal && intent.EigenvalueQubits > MaxEigenvalueQubits then
            Error(
                QuantumError.ValidationError(
                    "EigenvalueQubits",
                    $"a non-diagonal matrix inverts with a rotation multiplexed over 2^k eigenvalue bins, so at most {MaxEigenvalueQubits} eigenvalue qubits, got {intent.EigenvalueQubits}"
                )
            )
        elif intent.Matrix.Dimension <> intent.InputVector.Dimension then
            Error(
                QuantumError.ValidationError(
                    "Dimensions",
                    $"Matrix ({intent.Matrix.Dimension}) and vector ({intent.InputVector.Dimension}) dimensions must match"
                )
            )
        else
            // If we have a diagonal matrix, prefer exact eigenvalues for normalization checks.
            let diagonalEigenvalues =
                if intent.Matrix.IsDiagonal then
                    let dim = intent.Matrix.Dimension
                    Array.init dim (fun i -> intent.Matrix.Elements[i * dim + i].Real)
                else
                    [||]

            // Avoid classical eigen-decomposition on the execution/planning path.
            // For validation we only need bounds for min/max eigenvalues.
            let (minEig, maxEig) =
                if intent.Matrix.IsDiagonal then
                    let absEigenvalues = diagonalEigenvalues |> Array.map abs
                    (Array.min absEigenvalues, Array.max absEigenvalues)
                else
                    let maxEig = abs (HHLTypes.estimateMaxEigenvalue intent.Matrix 1000 1e-9)
                    let minEig = abs (HHLTypes.estimateMinEigenvalue intent.Matrix 1000 1e-9)
                    (minEig, maxEig)

            if minEig < intent.MinEigenvalue then
                Error(QuantumError.ValidationError("Matrix", $"Near-singular matrix (min eigenvalue = {minEig})"))
            else
                let conditionNumber =
                    if minEig > 0.0 then
                        maxEig / minEig
                    else
                        Double.PositiveInfinity

                Ok(diagonalEigenvalues, minEig, conditionNumber, maxEig)

    let private clampToUnit (x: float) : float =
        if x > 1.0 then 1.0
        elif x < -1.0 then -1.0
        else x

    let private inversionRotationAngle
        (method: EigenvalueInversionMethod)
        (eigenvalue: float)
        (minEigenvalue: float)
        : Result<float, QuantumError> =
        if abs eigenvalue < minEigenvalue then
            Error(QuantumError.ValidationError("eigenvalue", $"too small: {eigenvalue}"))
        else
            match method with
            | EigenvalueInversionMethod.ExactRotation normalizationConstant
            | EigenvalueInversionMethod.LinearApproximation normalizationConstant ->
                let invLambda = normalizationConstant / eigenvalue
                Ok(2.0 * Math.Asin(clampToUnit invLambda))
            | EigenvalueInversionMethod.PiecewiseLinear segments ->
                let absLambda = abs eigenvalue

                let constant =
                    segments
                    |> Array.tryFind (fun (minL, maxL, _) -> absLambda >= minL && absLambda < maxL)
                    |> Option.map (fun (_, _, c) -> c)
                    |> Option.defaultValue 1.0

                let invLambda = constant / eigenvalue
                Ok(2.0 * Math.Asin(clampToUnit invLambda))

    /// Build the semantic HHL operation used to probe backend support (SupportsOperation) and
    /// to drive the native intent path on backends that implement AlgorithmOperation.HHL.
    let private hhlIntentOp (intent: HhlExecutionIntent) (diagonalEigenvalues: float[]) : QuantumOperation =
        let inversionMethod =
            match intent.InversionMethod with
            | EigenvalueInversionMethod.ExactRotation c -> HhlEigenvalueInversionMethod.ExactRotation c
            | EigenvalueInversionMethod.LinearApproximation c -> HhlEigenvalueInversionMethod.LinearApproximation c
            | EigenvalueInversionMethod.PiecewiseLinear segments ->
                HhlEigenvalueInversionMethod.PiecewiseLinear segments

        QuantumOperation.Algorithm(
            AlgorithmOperation.HHL
                {
                    EigenvalueQubits = intent.EigenvalueQubits
                    SolutionQubits = intent.SolutionQubits
                    DiagonalEigenvalues = diagonalEigenvalues
                    InversionMethod = inversionMethod
                    MinEigenvalue = intent.MinEigenvalue
                }
        )

    /// Multi-controlled X (|1…1⟩-controlled), expressed as H · MCZ · H.
    let private multiControlledXGates (controls: int list) (target: int) : CircuitBuilder.Gate list =
        match controls with
        | [] -> [ CircuitBuilder.X target ]
        | _ ->
            [
                CircuitBuilder.H target
                CircuitBuilder.MCZ(controls, target)
                CircuitBuilder.H target
            ]

    /// Multi-controlled RY (generalizes the CRY decomposition by replacing CNOT with MCX).
    let private multiControlledRyGates (controls: int list) (target: int) (theta: float) : CircuitBuilder.Gate list =
        if abs theta < 1e-12 then
            []
        elif controls.IsEmpty then
            [ CircuitBuilder.RY(target, theta) ]
        else
            let mcx = multiControlledXGates controls target

            [ CircuitBuilder.RY(target, theta / 2.0) ]
            @ mcx
            @ [ CircuitBuilder.RY(target, -theta / 2.0) ]
            @ mcx

    let private buildLoweringOps
        (intent: HhlExecutionIntent)
        (spectrumEigenvalues: float[])
        (maxEig: float)
        : Result<QuantumOperation list * int * int, QuantumError> =

        let ancillaQubit = intent.EigenvalueQubits + intent.SolutionQubits

        if intent.Matrix.IsDiagonal then
            // Diagonal path: eigenvalue λ_i is the i-th diagonal entry, whose eigenvector is the
            // solution-register basis state |i⟩. Invert with a multiplexed ancilla rotation
            // controlled by the solution register — RY(θ_i) with θ_i = 2·asin(C/λ_i), applied
            // per basis state. No QPE is required (the eigenvalues are known exactly), so this
            // genuinely produces A⁻¹|b⟩ ∝ Σ_i (b_i/λ_i)|i⟩ after post-selecting ancilla = |1⟩.
            let solutionQubits =
                [
                    intent.EigenvalueQubits .. intent.EigenvalueQubits + intent.SolutionQubits - 1
                ]

            let solutionQubitArray = solutionQubits |> List.toArray
            let solutionDim = 1 <<< intent.SolutionQubits

            let angleResults =
                Array.init solutionDim (fun i ->
                    let lambda =
                        if i < spectrumEigenvalues.Length then
                            spectrumEigenvalues[i]
                        else
                            spectrumEigenvalues[0]

                    inversionRotationAngle intent.InversionMethod lambda intent.MinEigenvalue)

            match
                angleResults
                |> Array.tryPick (function
                    | Error e -> Some e
                    | Ok _ -> None)
            with
            | Some err -> Error err
            | None ->
                let angles =
                    angleResults
                    |> Array.map (function
                        | Ok theta -> theta
                        | Error _ -> 0.0)

                let multiplexedRyGates =
                    [ 0 .. solutionDim - 1 ]
                    |> List.collect (fun i ->
                        let theta = angles[i]

                        if abs theta < 1e-12 then
                            []
                        else
                            // Flip the solution qubits where i has 0 bits, so |i⟩ maps to all-ones.
                            let xFlips =
                                [ 0 .. intent.SolutionQubits - 1 ]
                                |> List.choose (fun bitIdx ->
                                    if ((i >>> bitIdx) &&& 1) = 0 then
                                        Some(CircuitBuilder.X solutionQubitArray[bitIdx])
                                    else
                                        None)

                            xFlips @ multiControlledRyGates solutionQubits ancillaQubit theta @ xFlips)

                let ops = multiplexedRyGates |> List.map QuantumOperation.Gate
                let gateCountEstimate = solutionDim * (intent.SolutionQubits + 3) + 10
                Ok(ops, gateCountEstimate, ancillaQubit)
        else
            result {
                // General-matrix path: perform QPE using controlled exp(-iAt), then apply an
                // ancilla rotation multiplexed by the eigenvalue register.
                //
                // Constraint: use gate-only Hamiltonian simulation (Trotter-Suzuki), not local-only
                // unitary synthesis of exp(-iAt).

                // Choose a phase scaling constant C so that phi = lambda / C lies in
                // (-1/4, 1/4]. Eigenvalue signs are unknown on this path (the classical
                // spectrum is only computed for diagonal matrices), so the scale must
                // leave room on BOTH sides of the phase circle: negative eigenvalues
                // wrap to phases in [3/4, 1). 4*maxEig keeps positive and negative
                // eigenvalues in disjoint halves with a guard band between them,
                // at the cost of one bit of QPE precision.
                let phaseScale = 4.0 * maxEig

                // We want U = exp(2π i * (A / phaseScale)) so that positive eigenvalues encode positive phases.
                // Our evolution primitive synthesizes exp(-i A t), so choose negative time: t0 = -2π / phaseScale.
                let baseTime = -2.0 * Math.PI / phaseScale

                let eigenQubits = [ 0 .. intent.EigenvalueQubits - 1 ]
                let eigenQubitArray = eigenQubits |> List.toArray

                let solutionQubits =
                    [
                        intent.EigenvalueQubits .. intent.EigenvalueQubits + intent.SolutionQubits - 1
                    ]

                let hadamards = eigenQubits |> List.map (CircuitBuilder.H >> QuantumOperation.Gate)

                let totalQubits = intent.EigenvalueQubits + intent.SolutionQubits + 1

                let toMatrix2D (matrix: HermitianMatrix) : Complex[,] =
                    let dim = matrix.Dimension
                    Array2D.init dim dim (fun i j -> matrix.Elements[i * dim + j])

                let matrix2D = toMatrix2D intent.Matrix

                let! pauliHamiltonian = TrotterSuzuki.decomposeMatrixToPauli matrix2D

                // Eigenvalue qubit j applies U^(2^j), U = exp(−iA·baseTime). QPE reads the phases
                // of ONE unitary, so every power is the same Trotter step repeated: 2^j times as
                // many steps for 2^j times the time. Terms that all commute split exactly in a
                // single step. Otherwise the step is sized so that its second-order error,
                // about (‖A‖·Δt)²/12 with ‖A‖·baseTime = π/2, stays below the phase register's
                // resolution 2^(2−k): 2^(k/2)/2 steps per baseTime.
                let commutes (a: TrotterSuzuki.PauliString) (b: TrotterSuzuki.PauliString) =
                    let clashes =
                        Array.fold2
                            (fun count pa pb -> if pa <> 'I' && pb <> 'I' && pa <> pb then count + 1 else count)
                            0
                            a.Operators
                            b.Operators

                    clashes % 2 = 0

                let allCommute =
                    pauliHamiltonian.Terms
                    |> List.forall (fun a -> pauliHamiltonian.Terms |> List.forall (commutes a))

                let stepsPerBaseTime =
                    max 2 (int (ceil (sqrt (float (1 <<< intent.EigenvalueQubits)) / 2.0)))

                let trotterOrder = 2

                let buildControlledEvolutionOps (controlQubit: int) (power: int) (time: float) : QuantumOperation list =
                    let config: TrotterSuzuki.TrotterConfig =
                        {
                            NumSteps = if allCommute then 1 else stepsPerBaseTime <<< power
                            Time = time
                            Order = trotterOrder
                        }

                    let evolved =
                        TrotterSuzuki.synthesizeControlledHamiltonianEvolution
                            controlQubit
                            pauliHamiltonian
                            config
                            (solutionQubits |> List.toArray)
                            (CircuitBuilder.empty totalQubits)

                    // Circuit.Gates is stored most-recent-first; restore forward order
                    evolved.Gates |> List.rev |> List.map QuantumOperation.Gate

                let controlledEvolutions =
                    eigenQubits
                    |> List.collect (fun j ->
                        let time = baseTime * float (1 <<< j)
                        buildControlledEvolutionOps j j time)

                let calculatePhaseAngle (k: int) (inverse: bool) : float =
                    let angle = 2.0 * Math.PI / float (1 <<< k)
                    if inverse then -angle else angle

                let buildQftLoweringOps (numQubits: int) (inverse: bool) : QuantumOperation list =
                    if inverse then
                        [ numQubits - 1 .. -1 .. 0 ]
                        |> List.collect (fun targetQubit ->
                            let phases =
                                [ numQubits - 1 .. -1 .. targetQubit + 1 ]
                                |> List.map (fun k ->
                                    let power = k - targetQubit + 1
                                    let angle = calculatePhaseAngle power true
                                    QuantumOperation.Gate(CircuitBuilder.CP(k, targetQubit, angle)))

                            let hOp = QuantumOperation.Gate(CircuitBuilder.H targetQubit)
                            phases @ [ hOp ])
                    else
                        [ 0 .. numQubits - 1 ]
                        |> List.collect (fun targetQubit ->
                            let hOp = QuantumOperation.Gate(CircuitBuilder.H targetQubit)

                            let phases =
                                [ targetQubit + 1 .. numQubits - 1 ]
                                |> List.map (fun k ->
                                    let power = k - targetQubit + 1
                                    let angle = calculatePhaseAngle power false
                                    QuantumOperation.Gate(CircuitBuilder.CP(k, targetQubit, angle)))

                            hOp :: phases)

                let inverseQft = buildQftLoweringOps intent.EigenvalueQubits true

                // Gate-only multiplexed/uniformly controlled RY.
                // For each eigen-register basis state |k⟩, apply RY(angles[k]) to ancilla.
                //
                // When ApplySwaps=false, the inverse QFT leaves the eigen register in bit-reversed order.
                // Compensate by bit-reversing k before mapping it to an estimated eigenvalue.
                let eigenRegisterSize = 1 <<< intent.EigenvalueQubits

                let bitReverse (value: int) : int =
                    let rec loop bitsRemaining v rev =
                        if bitsRemaining = 0 then
                            rev
                        else
                            loop (bitsRemaining - 1) (v >>> 1) ((rev <<< 1) ||| (v &&& 1))

                    loop intent.EigenvalueQubits value 0

                let angleResults =
                    Array.init eigenRegisterSize (fun k ->
                        if k = 0 then
                            Ok 0.0
                        else
                            let canonicalK = bitReverse k
                            // QPE phases live on a circle: a negative eigenvalue -|λ| shows up
                            // as phase 1 - |λ|/phaseScale, i.e. register values in the upper
                            // half encode negative eigenvalues. Unwrap before inverting, or a
                            // λ < 0 component is treated as phaseScale - |λ| (wrong sign and
                            // magnitude). The diagonal fast path already receives signed λ.
                            let signedK =
                                if canonicalK >= eigenRegisterSize / 2 then
                                    canonicalK - eigenRegisterSize
                                else
                                    canonicalK

                            let lambdaEst = (float signedK / float eigenRegisterSize) * phaseScale

                            // Avoid saturation: ensure the normalization constant is <= |estimated eigenvalue|.
                            let safeMethod =
                                match intent.InversionMethod with
                                | EigenvalueInversionMethod.ExactRotation c ->
                                    EigenvalueInversionMethod.ExactRotation(min c (abs lambdaEst))
                                | EigenvalueInversionMethod.LinearApproximation c ->
                                    EigenvalueInversionMethod.LinearApproximation(min c (abs lambdaEst))
                                | EigenvalueInversionMethod.PiecewiseLinear _ -> intent.InversionMethod

                            inversionRotationAngle safeMethod lambdaEst intent.MinEigenvalue)

                let firstAngleError =
                    angleResults
                    |> Array.tryPick (function
                        | Error e -> Some e
                        | Ok _ -> None)

                match firstAngleError with
                | Some err -> return! Error err
                | None ->

                    let angles =
                        angleResults
                        |> Array.map (function
                            | Ok theta -> theta
                            | Error _ -> 0.0) // safe: no errors remain

                    let multiplexedRyGates =
                        [ 0 .. eigenRegisterSize - 1 ]
                        |> List.collect (fun k ->
                            let theta = angles[k]

                            if abs theta < 1e-12 then
                                []
                            else
                                // Flip controls where k has 0 bits so that k maps to all-ones.
                                let xFlips =
                                    [ 0 .. intent.EigenvalueQubits - 1 ]
                                    |> List.choose (fun bitIdx ->
                                        if ((k >>> bitIdx) &&& 1) = 0 then
                                            Some(CircuitBuilder.X eigenQubitArray[bitIdx])
                                        else
                                            None)

                                xFlips @ multiControlledRyGates eigenQubits ancillaQubit theta @ xFlips)

                    let multiplexedRy = multiplexedRyGates |> List.map QuantumOperation.Gate

                    let forwardQft = buildQftLoweringOps intent.EigenvalueQubits false

                    let controlledUncompute =
                        eigenQubits
                        |> List.collect (fun j ->
                            let time = -baseTime * float (1 <<< j)
                            buildControlledEvolutionOps j j time)

                    let hadamardsUncompute =
                        eigenQubits |> List.map (CircuitBuilder.H >> QuantumOperation.Gate)

                    // Gate count estimate: rough but monotonic.
                    let gateCountEstimate =
                        let qpeOps = hadamards.Length + controlledEvolutions.Length + inverseQft.Length
                        let invOps = multiplexedRy.Length

                        let uncomputeOps =
                            forwardQft.Length + controlledUncompute.Length + hadamardsUncompute.Length

                        qpeOps + invOps + uncomputeOps + 10

                    let ops =
                        hadamards
                        @ controlledEvolutions
                        @ inverseQft
                        @ multiplexedRy
                        @ forwardQft
                        @ controlledUncompute
                        @ hadamardsUncompute

                    return (ops, gateCountEstimate, ancillaQubit)
            }


    /// Transpile gate operations into the backend's gate set. Some decompositions (e.g.,
    /// MCZ -> CCX -> {RZ,CNOT,...}) require multiple passes, so this iterates to a bounded
    /// fixpoint to emit only backend-native gates. Non-gate operations never appear in a
    /// lowering; a list holding one is returned unchanged.
    let private transpileOpsForBackend
        (backend: IQuantumBackend)
        (totalQubits: int)
        (ops: QuantumOperation list)
        : QuantumOperation list =
        let gateOps =
            ops
            |> List.choose (function
                | QuantumOperation.Gate gate -> Some gate
                | _ -> None)

        if gateOps.Length = ops.Length then
            let circuit: CircuitBuilder.Circuit =
                {
                    QubitCount = totalQubits
                    Gates = gateOps
                }

            let rec transpileToFixpoint remaining (current: CircuitBuilder.Circuit) =
                if remaining <= 0 then
                    current
                else
                    let next = GateTranspiler.transpileForBackend backend.Name current

                    if next.Gates = current.Gates then
                        next
                    else
                        transpileToFixpoint (remaining - 1) next

            let transpiled = transpileToFixpoint 5 circuit
            transpiled.Gates |> List.map QuantumOperation.Gate
        else
            ops

    let plan
        (backend: IQuantumBackend)
        (intent: HhlExecutionIntent)
        : Result<HhlPlan * float[] * int * float, QuantumError> =
        result {
            match backend.NativeStateType with
            | QuantumStateType.Annealing ->
                return!
                    Error(
                        QuantumError.OperationError(
                            "HHL",
                            $"Backend '{backend.Name}' does not support HHL (native state type: {backend.NativeStateType})"
                        )
                    )
            | _ ->
                match intent.Exactness with
                | Exactness.Approximate epsilon when epsilon <= 0.0 ->
                    return! Error(QuantumError.ValidationError("Exactness", "epsilon must be positive"))
                | _ ->
                    let! (spectrumEigenvalues, _minEig, conditionNumber, maxEig) = validateIntent intent
                    let ancillaQubit = intent.EigenvalueQubits + intent.SolutionQubits

                    let op = hhlIntentOp intent spectrumEigenvalues
                    let exactness = intent.Exactness

                    // Intent-first routing: backends that natively support the HHL intent
                    // (LocalBackend simulator, TopologicalBackend) execute it directly — this is how
                    // the same algorithm runs on both gated and topological hardware. Backends without
                    // native HHL support (e.g. gate-only Rigetti) get the explicit gate lowering, which
                    // performs genuine multiplexed eigenvalue inversion.
                    if intent.Matrix.IsDiagonal && backend.SupportsOperation op then
                        return
                            (HhlPlan.ExecuteNatively(toCoreIntent intent, exactness),
                             spectrumEigenvalues,
                             ancillaQubit,
                             conditionNumber)
                    else
                        let! (ops, _gateCount, _ancillaQubit) =
                            buildLoweringOps intent spectrumEigenvalues maxEig

                        // Backends (Rigetti/IonQ/etc.) require transpilation into their supported gate sets.
                        // `UnifiedBackend.applySequence` does not transpile, so we must do it during planning.
                        let transpiledOps =
                            transpileOpsForBackend backend (intent.EigenvalueQubits + intent.SolutionQubits + 1) ops

                        if transpiledOps |> List.forall backend.SupportsOperation then
                            return
                                (HhlPlan.ExecuteViaOps(transpiledOps, exactness),
                                 spectrumEigenvalues,
                                 ancillaQubit,
                                 conditionNumber)
                        else
                            return!
                                Error(
                                    QuantumError.OperationError(
                                        "HHL",
                                        $"Backend '{backend.Name}' does not support required operations for HHL"
                                    )
                                )
        }

    let private executePlan
        (backend: IQuantumBackend)
        (state: QuantumState)
        (plan: HhlPlan)
        : Result<QuantumState, QuantumError> =

        match plan with
        | HhlPlan.ExecuteNatively(intent, _) ->
            backend.ApplyOperation (QuantumOperation.Algorithm(AlgorithmOperation.HHL intent)) state
        | HhlPlan.ExecuteViaOps(ops, _) -> UnifiedBackend.applySequence backend ops state

    /// HHL as one submitted circuit, for a backend that runs complete circuits only.
    ///
    /// A job starts from |0…0⟩ and cannot be handed a prepared state vector, so |b⟩ is
    /// prepared by gates (Möttönen) on the solution register inside the circuit, followed by
    /// the same inversion lowering the gate-by-gate route uses, transpiled the same way.
    ///
    /// Readout is by measurement: the returned state carries outcome frequencies (on a sampling
    /// backend) or exact probabilities, and only |amplitude|² of it is read. Post-selecting the
    /// outcomes with ancilla = |1⟩ and the eigenvalue register |0⟩ gives |x_i|². Signs and
    /// relative phases are not in computational-basis counts, so the result holds magnitudes
    /// and says so (HhlReadout.MeasuredMagnitudes); executeWithRelativePhases runs the
    /// interference circuits that recover them.
    ///
    /// wholeCircuitRun is one such job: |b⟩ prepared by gates, the inversion lowering, then
    /// `analysis` (gates on the solution register only, applied after the inversion), all
    /// transpiled together and submitted as one circuit. Returns P(ancilla = 1), the
    /// probability of each solution index with ancilla = 1 and the eigenvalue register |0⟩,
    /// the state, the submitted gate count and the classical spectrum estimate. Readout folds
    /// over the measured outcomes, so it holds for any width the backend runs.
    let private wholeCircuitRun
        (backend: IQuantumBackend)
        (intent: HhlExecutionIntent)
        (analysis: CircuitBuilder.Gate list)
        : Result<float * float[] * QuantumState * int * float[], QuantumError> =
        result {
            let totalQubits = intent.EigenvalueQubits + intent.SolutionQubits + 1
            let! (spectrumEigenvalues, _minEig, _conditionNumber, maxEig) = validateIntent intent

            let! (inversionOps, _gateCount, _ancilla) =
                buildLoweringOps intent spectrumEigenvalues maxEig

            let solutionQubits =
                Array.init intent.SolutionQubits (fun i -> intent.EigenvalueQubits + i)

            let preparationOps =
                (CircuitBuilder.empty totalQubits
                 |> MottonenStatePreparation.prepareStateFromAmplitudes intent.InputVector.Components solutionQubits)
                    .Gates
                // Circuit.Gates is stored most-recent-first; restore program order.
                |> List.rev
                |> List.map QuantumOperation.Gate

            let analysisOps = analysis |> List.map QuantumOperation.Gate

            let ops =
                transpileOpsForBackend backend totalQubits (preparationOps @ inversionOps @ analysisOps)

            let! finalState = UnifiedBackend.submitAsCircuit backend totalQubits ops

            let ancillaQubit = intent.EigenvalueQubits + intent.SolutionQubits
            let selected = Array.zeroCreate (1 <<< intent.SolutionQubits)

            // One pass over the measured outcomes: never an array over all 2^totalQubits, so the
            // eigenvalue register can be as wide as the backend runs.
            let! success =
                finalState
                |> QuantumState.foldOutcomes
                    (fun success bit p ->
                        if bit ancillaQubit = 0 then
                            success
                        else
                            let eigenvalueZero =
                                Seq.forall (fun q -> bit q = 0) (seq { 0 .. intent.EigenvalueQubits - 1 })

                            if eigenvalueZero then
                                let mutable i = 0

                                for k in 0 .. intent.SolutionQubits - 1 do
                                    i <- i ||| (bit (intent.EigenvalueQubits + k) <<< k)

                                selected.[i] <- selected.[i] + p

                            success + p)
                    0.0
                |> function
                    | Some s -> Ok s
                    | None ->
                        Error(
                            QuantumError.OperationError(
                                "HHL",
                                "The backend returned a state without basis-state probabilities"
                            )
                        )

            return (success, selected, finalState, ops.Length, spectrumEigenvalues)
        }

    let private executeWholeCircuit
        (backend: IQuantumBackend)
        (intent: HhlExecutionIntent)
        (config: HHLConfig)
        : Result<HHLResult, QuantumError> =
        result {
            let! (successProb, selected, finalState, gateCount, spectrumEigenvalues) =
                wholeCircuitRun backend intent []

            let postSelectionSuccess = successProb > 0.0

            let magnitudes =
                if intent.UsePostSelection && postSelectionSuccess then
                    selected |> Array.map (fun p -> sqrt (p / successProb))
                else
                    selected |> Array.map sqrt

            let solution = magnitudes |> Array.map (fun m -> Complex(m, 0.0))

            let solutionAmplitudes =
                solution
                |> Array.indexed
                |> Array.filter (fun (_, amp) -> amp.Magnitude > 1e-10)
                |> Map.ofArray
                |> fun amps -> if Map.isEmpty amps then None else Some amps

            let extractedEigenvalues = extractEigenvalues intent.EigenvalueQubits finalState

            return
                {
                    Solution = solution
                    Readout = HhlReadout.MeasuredMagnitudes
                    SuccessProbability = successProb
                    EstimatedEigenvalues =
                        if extractedEigenvalues.Length > 0 then
                            extractedEigenvalues
                        else
                            spectrumEigenvalues
                    GateCount = gateCount
                    PostSelectionSuccess = postSelectionSuccess
                    Config = config
                    Fidelity = None
                    SolutionAmplitudes = solutionAmplitudes
                }
        }

    /// <summary>
    /// Execute HHL algorithm to solve Ax = b.
    /// </summary>
    /// <param name="config">HHL configuration</param>
    /// <param name="backend">Quantum backend</param>
    /// <returns>HHL result with solution information or error</returns>
    /// <remarks>
    /// Supports two execution strategies:
    /// - Diagonal matrices: may execute via native `AlgorithmOperation.HHL` intent on backends that support it.
    /// - General Hermitian matrices: executes via explicit gate lowering (QPE + Trotter-Suzuki simulation + multiplexed rotation),
    ///   then backend-specific gate transpilation during planning.
    ///
    /// A backend that runs complete circuits only (cloud hardware) gets the whole circuit as one
    /// job, with |b⟩ prepared by gates, and the solution read from measured frequencies: the
    /// result then holds |x_i| without signs or phases (Readout = MeasuredMagnitudes).
    /// </remarks>
    let execute (config: HHLConfig) (backend: IQuantumBackend) : Result<HHLResult, QuantumError> =

        let intent = toExecutionIntent config
        let totalQubits = intent.EigenvalueQubits + intent.SolutionQubits + 1

        // Route order: the native intent where the plan chose it, otherwise the lowering gate
        // by gate; either one refused as incremental application falls back to the whole
        // circuit submitted as one job. Every other error surfaces unchanged. On the gate route
        // a whole-circuit backend is asked first (on a one-qubit probe state), so the dense 2^n
        // input state of the incremental route is never built for it.
        let incremental () =
            result {
                let! (plan, diagonalEigenvalues, ancillaQubit, _conditionNumber) =
                    plan backend intent

                let refusesGates =
                    match plan with
                    | HhlPlan.ExecuteViaOps _ ->
                        WholeCircuit.refusesIncremental backend (QuantumState.StateVector(StateVector.init 1))
                    | HhlPlan.ExecuteNatively _ -> false

                if refusesGates then
                    return!
                        Error(
                            QuantumError.OperationError("ApplyOperation", "HHL: backend refuses incremental application")
                        )
                else
                    let! inputState = prepareInputState intent.InputVector totalQubits backend
                    let! invertedState = executePlan backend inputState plan
                    return (diagonalEigenvalues, ancillaQubit, invertedState)
            }

        match incremental () with
        | Error e when UnifiedBackend.isIncrementalUnsupported e -> executeWholeCircuit backend intent config
        | Error e -> Error e
        | Ok(diagonalEigenvalues, ancillaQubit, invertedState) ->

            result {

                let successProb = calculateSuccessProbability ancillaQubit invertedState

                let! finalState, postSelectionSuccess =
                    if intent.UsePostSelection then
                        match postSelectAncilla ancillaQubit invertedState with
                        | Ok selected -> Ok(selected, true)
                        | Error _ -> Ok(invertedState, false)
                    else
                        Ok(invertedState, true)

                let extractedEigenvalues = extractEigenvalues intent.EigenvalueQubits finalState

                let finalEigenvalues =
                    if extractedEigenvalues.Length > 0 then
                        extractedEigenvalues
                    else
                        diagonalEigenvalues

                let solutionAmps =
                    extractSolutionAmplitudes intent.EigenvalueQubits intent.SolutionQubits ancillaQubit finalState

                let solution =
                    match finalState with
                    | QuantumState.StateVector stateVec ->
                        let solutionDim = 1 <<< intent.SolutionQubits
                        let ancillaMask = 1 <<< ancillaQubit

                        Array.init solutionDim (fun i ->
                            let basisIndex = (i <<< intent.EigenvalueQubits) ||| ancillaMask
                            StateVector.getAmplitude basisIndex stateVec)
                    | QuantumState.FusionSuperposition fs ->
                        let amplitudeVec = fs.GetAmplitudeVector()
                        let solutionDim = 1 <<< intent.SolutionQubits
                        let ancillaMask = 1 <<< ancillaQubit

                        Array.init solutionDim (fun i ->
                            let basisIndex = (i <<< intent.EigenvalueQubits) ||| ancillaMask
                            amplitudeVec.[basisIndex])
                    | _ -> Array.create intent.Matrix.Dimension Complex.Zero

                let gateCount =
                    // Mirror the original estimate (independent of chosen plan).
                    let qpeGates = intent.EigenvalueQubits * intent.EigenvalueQubits
                    let inversionGates = intent.EigenvalueQubits
                    let inverseQpeGates = qpeGates
                    qpeGates + inversionGates + inverseQpeGates + 10

                return
                    {
                        Solution = solution
                        Readout = HhlReadout.Amplitudes
                        SuccessProbability = successProb
                        EstimatedEigenvalues = finalEigenvalues
                        GateCount = gateCount
                        PostSelectionSuccess = postSelectionSuccess
                        Config = config
                        Fidelity = None
                        SolutionAmplitudes = solutionAmps
                    }
            }

    // ========================================================================
    // RELATIVE PHASES ON WHOLE-CIRCUIT BACKENDS
    // ========================================================================

    /// Result of executeWithRelativePhases.
    type HhlPhasedResult =
        {
            /// The HHL result. On a whole-circuit backend Readout = MeasuredRelativePhases and
            /// Solution holds the post-selected amplitudes, normalised as on the exact route, up
            /// to one global phase and shot noise; elsewhere it is execute's result unchanged.
            Result: HHLResult

            /// Circuits submitted as whole-circuit jobs: 1 + S interference circuits for a real
            /// system (1 + 2S for a complex one), S = SolutionQubits; 0 when the backend gave
            /// state access (execute's gate-by-gate or native route, no job submitted).
            Circuits: int
        }

    /// Relative phases of the post-selected solution amplitudes y_i from interference readouts.
    ///
    /// `magnitudes` are |y_i|. `realParts.[q]` holds, per pair (i, i + 2^q) with bit q of i
    /// clear, Re(conj y_i · y_(i+2^q)), and `imaginaryParts.[q]` the imaginary parts (None for
    /// a real system, whose solution is real). Pairs differing in one bit form the hypercube on
    /// the solution indices; phases are propagated from the largest component along a maximum
    /// spanning tree of that graph weighted by |y_i|·|y_j|, so every sign is read from the
    /// best-conditioned pair available (a near-zero component never decides another's sign).
    let internal assemblePhases
        (magnitudes: float[])
        (realParts: Map<int * int, float>)
        (imaginaryParts: Map<int * int, float> option)
        : Complex[] =
        let n = magnitudes.Length

        let edges =
            realParts
            |> Map.toList
            |> List.map (fun ((i, j), re) ->
                let im =
                    imaginaryParts |> Option.bind (Map.tryFind (i, j)) |> Option.defaultValue 0.0

                (i, j, Complex(re, im)))
            |> List.sortByDescending (fun (i, j, _) -> magnitudes.[i] * magnitudes.[j])

        let phases = Array.create n nan

        if n > 0 then
            let root = [| 0 .. n - 1 |] |> Array.maxBy (fun i -> magnitudes.[i])
            phases.[root] <- 0.0

            // Prim's algorithm on the sorted edges: repeatedly take the heaviest edge with
            // exactly one end placed. c = conj y_i · y_j, so φ_j = φ_i + arg c.
            let rec grow () =
                let next =
                    edges
                    |> List.tryFind (fun (i, j, _) -> Double.IsNaN phases.[i] <> Double.IsNaN phases.[j])

                match next with
                | Some(i, j, c) ->
                    if Double.IsNaN phases.[j] then
                        phases.[j] <- phases.[i] + c.Phase
                    else
                        phases.[i] <- phases.[j] - c.Phase

                    grow ()
                | None -> ()

            grow ()

        Array.init n (fun i ->
            let phase = if Double.IsNaN phases.[i] then 0.0 else phases.[i]
            Complex.FromPolarCoordinates(magnitudes.[i], phase))

    /// HHL whose solution carries its relative signs and phases on every backend.
    ///
    /// On a backend with state access (LocalBackend, TopologicalBackend) this is `execute`: the
    /// amplitudes are read exactly. On a backend that runs complete circuits only (cloud
    /// hardware), `execute` measures |x_i| alone (HhlReadout.MeasuredMagnitudes), so this runs
    /// interference circuits as well, each the same HHL circuit followed by a basis change on
    /// ONE solution qubit q, then measured and post-selected like the magnitude circuit
    /// (ancilla |1⟩, eigenvalue register |0⟩). The basis change acts on the solution register
    /// only, so it maps the post-selected branch y to Uy without mixing in other branches:
    /// - H on q: outcomes i and i + 2^q (bit q of i clear) have probabilities
    ///   |y_i ± y_(i+2^q)|²/2, whose difference is 2·Re(conj y_i · y_(i+2^q));
    /// - RX(π/2) on q (the Y basis, native on cloud targets): the difference is
    ///   2·Im(conj y_i · y_(i+2^q)).
    /// With S solution qubits these give the product for every pair differing in one bit,
    /// which connects all 2^S components; assemblePhases turns them into phases. A real system
    /// (real A and b, as in least squares) has a real solution, so only the S Hadamard circuits
    /// are run: 1 + S jobs in all, 1 + 2S for a complex system. Shot noise makes the sign of a
    /// pair unreliable only when both components are small, which assemblePhases avoids.
    let executeWithRelativePhases
        (config: HHLConfig)
        (backend: IQuantumBackend)
        : Result<HhlPhasedResult, QuantumError> =
        match execute config backend with
        | Error e -> Error e
        | Ok result when result.Readout <> HhlReadout.MeasuredMagnitudes -> Ok { Result = result; Circuits = 0 }
        | Ok magnitudeResult ->
            let intent = toExecutionIntent config
            let eigenvalueQubits = intent.EigenvalueQubits
            let solutionQubits = intent.SolutionQubits
            let solutionDim = 1 <<< solutionQubits

            let isReal =
                config.Matrix.Elements |> Array.forall (fun c -> abs c.Imaginary < 1e-12)
                && config.InputVector.Components |> Array.forall (fun c -> abs c.Imaginary < 1e-12)

            /// Per pair (i, i + 2^q): (P(i) − P(i + 2^q)) / 2 of the post-selected branch after
            /// `gate` on solution qubit q, normalised like the magnitude readout (over P(ancilla = 1)).
            let pairProducts (gate: int -> CircuitBuilder.Gate) (q: int) =
                wholeCircuitRun backend intent [ gate (eigenvalueQubits + q) ]
                |> Result.map (fun (success, probabilities, _, _, _) ->
                    let norm =
                        if config.UsePostSelection && success > 0.0 then
                            success
                        else
                            1.0

                    let selected i = probabilities.[i] / norm

                    [
                        for i in 0 .. solutionDim - 1 do
                            if (i >>> q) &&& 1 = 0 then
                                let j = i ||| (1 <<< q)
                                yield (i, j), (selected i - selected j) / 2.0
                    ])

            let collect (gate: int -> CircuitBuilder.Gate) =
                [ 0 .. solutionQubits - 1 ]
                |> List.fold
                    (fun acc q ->
                        acc
                        |> Result.bind (fun pairs -> pairProducts gate q |> Result.map (fun p -> pairs @ p)))
                    (Ok [])
                |> Result.map Map.ofList

            let imaginary =
                if isReal then
                    Ok None
                else
                    collect (fun q -> CircuitBuilder.RX(q, Math.PI / 2.0)) |> Result.map Some

            collect CircuitBuilder.H
            |> Result.bind (fun realParts ->
                imaginary
                |> Result.map (fun imaginaryParts ->
                    let magnitudes = magnitudeResult.Solution |> Array.map (fun c -> c.Magnitude)
                    let solution = assemblePhases magnitudes realParts imaginaryParts

                    let amplitudes =
                        solution
                        |> Array.indexed
                        |> Array.filter (fun (_, amp) -> amp.Magnitude > 1e-10)
                        |> Map.ofArray

                    {
                        Result =
                            { magnitudeResult with
                                Solution = solution
                                Readout = HhlReadout.MeasuredRelativePhases
                                SolutionAmplitudes = if Map.isEmpty amplitudes then None else Some amplitudes
                            }
                        Circuits = 1 + solutionQubits * (if isReal then 1 else 2)
                    }))

    // ========================================================================
    // CONVENIENCE FUNCTIONS
    // ========================================================================

    /// <summary>
    /// Solve 2×2 diagonal system: [[λ₁, 0], [0, λ₂]] * x = b.
    /// </summary>
    /// <param name="eigenvalues">Tuple of (λ₁, λ₂)</param>
    /// <param name="inputVector">Tuple of (b₀, b₁)</param>
    /// <param name="backend">Quantum backend</param>
    /// <returns>HHL result or error</returns>
    /// <remarks>
    /// Classical solution: x = [b₀/λ₁, b₁/λ₂]
    ///
    /// Example: Solve [[2,0],[0,3]] * x = [1,1]
    /// Expected: x ≈ [0.5, 0.333...]
    /// </remarks>
    /// <example>
    /// <code>
    /// match solve2x2Diagonal (2.0, 3.0) (Complex(1.0, 0.0), Complex(1.0, 0.0)) backend with
    /// | Ok result -> printfn "κ = %A, success = %f"
    ///                   result.Config.Matrix.ConditionNumber
    ///                   result.SuccessProbability
    /// | Error err -> printfn "Error: %A" err
    /// </code>
    /// </example>
    let solve2x2Diagonal
        (eigenvalues: float * float)
        (inputVector: Complex * Complex)
        (backend: IQuantumBackend)
        : Result<HHLResult, QuantumError> =

        result {
            let (lambda1, lambda2) = eigenvalues
            let (b0, b1) = inputVector

            // Create diagonal matrix
            let! matrix = HHLTypes.createDiagonalMatrix [| lambda1; lambda2 |]

            // Create input vector
            let! vector = HHLTypes.createQuantumVector [| b0; b1 |]

            // Create configuration
            let! config = HHLTypes.defaultConfig matrix vector

            // Execute HHL
            let! result = execute config backend

            return result
        }

    /// <summary>
    /// Solve 4×4 diagonal system with given eigenvalues and input vector.
    /// </summary>
    /// <param name="eigenvalues">Array of 4 eigenvalues [λ₀, λ₁, λ₂, λ₃]</param>
    /// <param name="inputVector">Array of 4 input components [b₀, b₁, b₂, b₃]</param>
    /// <param name="backend">Quantum backend</param>
    /// <returns>HHL result or error</returns>
    let solve4x4Diagonal
        (eigenvalues: float[])
        (inputVector: Complex[])
        (backend: IQuantumBackend)
        : Result<HHLResult, QuantumError> =

        // Early validation
        if eigenvalues.Length <> 4 then
            Error(QuantumError.ValidationError("eigenvalues", "must have exactly 4 elements"))
        elif inputVector.Length <> 4 then
            Error(QuantumError.ValidationError("inputVector", "must have exactly 4 elements"))
        else
            result {
                let! matrix = HHLTypes.createDiagonalMatrix eigenvalues
                let! vector = HHLTypes.createQuantumVector inputVector

                let! config = HHLTypes.defaultConfig matrix vector
                return! execute config backend
            }

    /// <summary>
    /// Solve diagonal system with identity matrix: I * x = b, so x = b.
    /// Useful for testing and validation.
    /// </summary>
    /// <param name="inputVector">Input vector (solution should equal this)</param>
    /// <param name="backend">Quantum backend</param>
    /// <returns>HHL result or error</returns>
    let solveIdentity (inputVector: Complex[]) (backend: IQuantumBackend) : Result<HHLResult, QuantumError> =

        // Early validation
        let n = inputVector.Length

        if (n &&& (n - 1)) <> 0 then
            Error(QuantumError.ValidationError("inputVector", "dimension must be power of 2"))
        else
            result {
                // Identity matrix: all eigenvalues = 1.0
                let eigenvalues = Array.create n 1.0

                let! matrix = HHLTypes.createDiagonalMatrix eigenvalues
                let! vector = HHLTypes.createQuantumVector inputVector

                let! config = HHLTypes.defaultConfig matrix vector
                return! execute config backend
            }
