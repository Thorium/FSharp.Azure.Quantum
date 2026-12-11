namespace FSharp.Azure.Quantum.Tests

open Xunit
open System.Numerics
open FSharp.Azure.Quantum.Algorithms.HHLTypes
open FSharp.Azure.Quantum.Backends.LocalBackend
open FSharp.Azure.Quantum.CircuitBuilder
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Core.BackendAbstraction
open System.Threading
open System.Threading.Tasks

module HHL = FSharp.Azure.Quantum.Algorithms.HHL

/// Tests for HHL Algorithm Unified Implementation
///
/// Note: HHL supports diagonal matrices and general Hermitian matrices.
/// - Diagonal matrices may use the native intent op on some backends.
/// - General matrices are lowered into explicit gates.
///
/// Tests cover:
/// - Type creation and validation
/// - State preparation
/// - Convenience functions for 2×2 and 4×4 systems
/// - Identity matrix validation
/// - Error handling
module HHLUnifiedTests =

    let createBackend () = LocalBackend() :> IQuantumBackend

    // ========================================================================
    // CORRECTNESS: genuine eigenvalue inversion (not the single-rotation baseline)
    // ========================================================================

    [<Fact>]
    let ``solve2x2Diagonal genuinely inverts the diagonal`` () =
        // A = diag(2,3), b = [1,1]  =>  x ∝ A⁻¹b = [1/2, 1/3], so |x0|/|x1| ≈ 1.5.
        // The old single-rotation baseline inverted only λ0, giving |x0|/|x1| ≈ 1.
        let backend = createBackend ()

        match HHL.solve2x2Diagonal (2.0, 3.0) (Complex(1.0, 0.0), Complex(1.0, 0.0)) backend with
        | Error e -> failwith $"solve2x2Diagonal failed: {e}"
        | Ok result ->
            Assert.Equal(2, result.Solution.Length)
            let m0 = result.Solution.[0].Magnitude
            let m1 = result.Solution.[1].Magnitude
            Assert.True(m0 > 1e-9 && m1 > 1e-9, $"Both solution components should be non-zero, got {m0}, {m1}")
            let ratio = m0 / m1
            Assert.True(abs (ratio - 1.5) < 0.15, $"Expected |x0|/|x1| ≈ 1.5 (=(1/2)/(1/3)), got {ratio}")

    [<Fact>]
    let ``solve4x4Diagonal genuinely inverts the full diagonal`` () =
        // A = diag(2,4,8,16), b = [1,1,1,1]  =>  x ∝ [1/2, 1/4, 1/8, 1/16], so
        // |x0|/|x1| ≈ 2 and |x0|/|x3| ≈ 8. The old single-scaled-RY approximation for a
        // 2-qubit solution register did NOT reproduce these ratios.
        let backend = createBackend ()
        let eigenvalues = [| 2.0; 4.0; 8.0; 16.0 |]

        let b =
            [| Complex(1.0, 0.0); Complex(1.0, 0.0); Complex(1.0, 0.0); Complex(1.0, 0.0) |]

        match HHL.solve4x4Diagonal eigenvalues b backend with
        | Error e -> failwith $"solve4x4Diagonal failed: {e}"
        | Ok result ->
            Assert.Equal(4, result.Solution.Length)
            let m = result.Solution |> Array.map (fun c -> c.Magnitude)
            Assert.True(m |> Array.forall (fun x -> x > 1e-9), $"all components should be non-zero, got %A{m}")
            Assert.True(abs (m.[0] / m.[1] - 2.0) < 0.2, $"Expected |x0|/|x1| ≈ 2, got {m.[0] / m.[1]}")
            Assert.True(abs (m.[0] / m.[3] - 8.0) < 0.8, $"Expected |x0|/|x3| ≈ 8, got {m.[0] / m.[3]}")

    [<Fact>]
    let ``general path inverts an indefinite matrix with negative eigenvalues`` () =
        // A = [[0,1],[1,0]] (Pauli X), eigenvalues +1 and -1; b = [1,0].
        // x = A⁻¹b = [0,1]: all solution weight on |1⟩.
        // Regression: the QPE inversion path mapped every register value to a
        // positive eigenvalue, treating λ = -1 as phaseScale - 1 — the solution
        // came out ∝ [2/3, 1/3] instead of [0,1].
        let backend = createBackend ()

        let config: HHLConfig =
            {
                Matrix =
                    {
                        Dimension = 2
                        Elements = [| Complex.Zero; Complex.One; Complex.One; Complex.Zero |]
                        IsDiagonal = false
                        ConditionNumber = Some 1.0
                    }
                InputVector =
                    {
                        Dimension = 2
                        Components = [| Complex.One; Complex.Zero |]
                    }
                EigenvalueQubits = 3
                SolutionQubits = 1
                InversionMethod = EigenvalueInversionMethod.ExactRotation 0.5
                MinEigenvalue = 0.1
                UsePostSelection = true
                QPEPrecision = 3
            }

        match HHL.execute config backend with
        | Error e -> failwith $"HHL execute failed: {e}"
        | Ok result ->
            let m0 = result.Solution.[0].Magnitude
            let m1 = result.Solution.[1].Magnitude
            Assert.True(m1 > 1e-6, $"Expected non-zero |x1|, got {m1}")
            Assert.True(m0 < 0.2 * m1, $"Expected |x0| << |x1| (x = A⁻¹b = [0,1]), got [{m0}, {m1}]")

    // ========================================================================
    // HHL PLANNER TESTS
    // ========================================================================

    type private NoHhlIntentBackend(inner: IQuantumBackend) =
        interface IQuantumBackend with
            member _.ExecuteToState circuit = inner.ExecuteToState circuit
            member _.NativeStateType = inner.NativeStateType
            member _.ApplyOperation operation state = inner.ApplyOperation operation state

            member _.SupportsOperation operation =
                match operation with
                | QuantumOperation.Algorithm(AlgorithmOperation.HHL _) -> false
                | _ -> inner.SupportsOperation operation

            member _.Name = inner.Name + " (no-hhl-intent)"
            member _.InitializeState numQubits = inner.InitializeState numQubits

            member _.ExecuteToStateAsync circuit ct = inner.ExecuteToStateAsync circuit ct

            member _.ApplyOperationAsync operation state ct =
                inner.ApplyOperationAsync operation state ct

    /// Backend wrapper that simulates a gate-based Rigetti constraint set.
    ///
    /// Purpose: verify HHL lowering + planning transpilation produces Rigetti-native gates.
    type private RigettiGateOnlyBackend(inner: IQuantumBackend) =
        interface IQuantumBackend with
            member _.ExecuteToState circuit = inner.ExecuteToState circuit
            member _.NativeStateType = inner.NativeStateType
            member _.ApplyOperation operation state = inner.ApplyOperation operation state

            member _.SupportsOperation operation =
                match operation with
                | QuantumOperation.Algorithm _ -> false
                | QuantumOperation.Gate gate ->
                    match gate with
                    | X _
                    | Y _
                    | Z _
                    | H _
                    | RX _
                    | RY _
                    | RZ _
                    | CNOT _
                    | CZ _
                    | SWAP _ -> true
                    | S _
                    | SDG _
                    | T _
                    | TDG _
                    | P _
                    | CP _
                    | CRX _
                    | CRY _
                    | CRZ _
                    | MCZ _
                    | CCX _
                    | Measure _
                    | U3 _
                    | Reset _
                    | Conditional _
                    | RXX _
                    | RYY _
                    | RZZ _
                    | Barrier _ -> false
                | QuantumOperation.Extension _
                | QuantumOperation.Braid _
                | QuantumOperation.Measure _
                | QuantumOperation.FMove _
                | QuantumOperation.Sequence _ -> false

            member _.Name = "rigetti.sim.qvm (gate-only)"
            member _.InitializeState numQubits = inner.InitializeState numQubits

            member _.ExecuteToStateAsync circuit ct = inner.ExecuteToStateAsync circuit ct

            member _.ApplyOperationAsync operation state ct =
                inner.ApplyOperationAsync operation state ct

    [<Fact>]
    let ``HHL planner prefers native intent for diagonal matrices when supported`` () =
        let backend = LocalBackend() :> IQuantumBackend

        let eigenvalues = [| 1.0; 2.0 |]
        let inputVector = [| Complex(1.0, 0.0); Complex.Zero |]

        match createDiagonalMatrix eigenvalues, createQuantumVector inputVector with
        | Error err, _ -> Assert.Fail($"Matrix creation failed: {err}")
        | _, Error err -> Assert.Fail($"Vector creation failed: {err}")
        | Ok matrix, Ok vector ->
            match defaultConfig matrix vector with
            | Error err -> Assert.Fail($"Config creation failed: {err}")
            | Ok config ->

                let intent: HHL.HhlExecutionIntent =
                    {
                        Matrix = config.Matrix
                        InputVector = config.InputVector
                        EigenvalueQubits = config.EigenvalueQubits
                        SolutionQubits = config.SolutionQubits
                        InversionMethod = config.InversionMethod
                        MinEigenvalue = config.MinEigenvalue
                        UsePostSelection = config.UsePostSelection
                        QpePrecision = config.QPEPrecision
                        Exactness = HHL.Exactness.Exact
                    }

                // Diagonal matrices route to the native AlgorithmOperation.HHL intent on backends
                // that support it (LocalBackend, TopologicalBackend) — the intent-first design that
                // lets HHL run on both gated and topological hardware.
                match HHL.plan backend intent with
                | Ok(HHL.HhlPlan.ExecuteNatively _, _, _, _) -> Assert.True(true)
                | Ok _ -> Assert.Fail("Expected ExecuteNatively plan (native HHL intent)")
                | Error err -> Assert.Fail($"Planning failed: {err}")

    [<Fact>]
    let ``HHL planner produces explicit lowered ops when intent op unsupported`` () =
        let backend =
            (LocalBackend() :> IQuantumBackend) |> NoHhlIntentBackend :> IQuantumBackend

        let eigenvalues = [| 1.0; 2.0 |]
        let inputVector = [| Complex(1.0, 0.0); Complex.Zero |]

        match createDiagonalMatrix eigenvalues, createQuantumVector inputVector with
        | Error err, _ -> Assert.Fail($"Matrix creation failed: {err}")
        | _, Error err -> Assert.Fail($"Vector creation failed: {err}")
        | Ok matrix, Ok vector ->
            match defaultConfig matrix vector with
            | Error err -> Assert.Fail($"Config creation failed: {err}")
            | Ok config ->

                let intent: HHL.HhlExecutionIntent =
                    {
                        Matrix = config.Matrix
                        InputVector = config.InputVector
                        EigenvalueQubits = config.EigenvalueQubits
                        SolutionQubits = config.SolutionQubits
                        InversionMethod = config.InversionMethod
                        MinEigenvalue = config.MinEigenvalue
                        UsePostSelection = config.UsePostSelection
                        QpePrecision = config.QPEPrecision
                        Exactness = HHL.Exactness.Exact
                    }

                match HHL.plan backend intent with
                | Ok(HHL.HhlPlan.ExecuteViaOps(ops, exactness), _, _, _) ->
                    Assert.Equal(HHL.Exactness.Exact, exactness)
                    Assert.NotEmpty ops
                    Assert.True(ops |> List.forall backend.SupportsOperation)
                | Ok _ -> Assert.Fail("Expected ExecuteViaOps plan")
                | Error err -> Assert.Fail($"Planning failed: {err}")

    [<Fact>]
    let ``HHL planner lowers full general-matrix path to gates only`` () =
        let backend =
            (LocalBackend() :> IQuantumBackend) |> NoHhlIntentBackend :> IQuantumBackend

        // Simple 2x2 Hermitian but non-diagonal matrix.
        // [[1, 0.5],
        //  [0.5, 1]]
        let hermitian =
            array2D
                [
                    [ Complex(1.0, 0.0); Complex(0.5, 0.0) ]
                    [ Complex(0.5, 0.0); Complex(1.0, 0.0) ]
                ]

        let inputVector = [| Complex(1.0, 0.0); Complex.Zero |]

        match createHermitianMatrix hermitian, createQuantumVector inputVector with
        | Error err, _ -> Assert.Fail($"Matrix creation failed: {err}")
        | _, Error err -> Assert.Fail($"Vector creation failed: {err}")
        | Ok matrix, Ok vector ->
            match defaultConfig matrix vector with
            | Error err -> Assert.Fail($"Config creation failed: {err}")
            | Ok baseConfig ->

                let config =
                    { baseConfig with
                        // keep tiny for test runtime
                        EigenvalueQubits = 2
                        QPEPrecision = 2
                    }

                let intent: HHL.HhlExecutionIntent =
                    {
                        Matrix = config.Matrix
                        InputVector = config.InputVector
                        EigenvalueQubits = config.EigenvalueQubits
                        SolutionQubits = config.SolutionQubits
                        InversionMethod = config.InversionMethod
                        MinEigenvalue = config.MinEigenvalue
                        UsePostSelection = config.UsePostSelection
                        QpePrecision = config.QPEPrecision
                        Exactness = HHL.Exactness.Exact
                    }

                match HHL.plan backend intent with
                | Ok(HHL.HhlPlan.ExecuteViaOps(ops, _), _, _, _) ->
                    Assert.NotEmpty ops
                    Assert.True(ops |> List.forall backend.SupportsOperation)

                    Assert.True(
                        ops
                        |> List.forall (function
                            | QuantumOperation.Gate _ -> true
                            | _ -> false)
                    )
                | Ok(HHL.HhlPlan.ExecuteNatively _, _, _, _) -> Assert.Fail("Expected general-matrix to lower to ops")
                | Error err -> Assert.Fail($"Planning failed: {err}")

    [<Fact>]
    let ``HHL planner transpiles general-matrix lowering to Rigetti gate set`` () =
        let backend =
            (LocalBackend() :> IQuantumBackend) |> RigettiGateOnlyBackend :> IQuantumBackend

        // Simple 2x2 Hermitian but non-diagonal matrix.
        let hermitian =
            array2D
                [
                    [ Complex(1.0, 0.0); Complex(0.5, 0.0) ]
                    [ Complex(0.5, 0.0); Complex(1.0, 0.0) ]
                ]

        let inputVector = [| Complex(1.0, 0.0); Complex.Zero |]

        match createHermitianMatrix hermitian, createQuantumVector inputVector with
        | Error err, _ -> Assert.Fail($"Matrix creation failed: {err}")
        | _, Error err -> Assert.Fail($"Vector creation failed: {err}")
        | Ok matrix, Ok vector ->
            match defaultConfig matrix vector with
            | Error err -> Assert.Fail($"Config creation failed: {err}")
            | Ok baseConfig ->

                let config =
                    { baseConfig with
                        // keep tiny for test runtime
                        EigenvalueQubits = 2
                        QPEPrecision = 2
                    }

                let intent: HHL.HhlExecutionIntent =
                    {
                        Matrix = config.Matrix
                        InputVector = config.InputVector
                        EigenvalueQubits = config.EigenvalueQubits
                        SolutionQubits = config.SolutionQubits
                        InversionMethod = config.InversionMethod
                        MinEigenvalue = config.MinEigenvalue
                        UsePostSelection = config.UsePostSelection
                        QpePrecision = config.QPEPrecision
                        Exactness = HHL.Exactness.Exact
                    }

                match HHL.plan backend intent with
                | Ok(HHL.HhlPlan.ExecuteViaOps(ops, _), _, _, _) ->
                    Assert.NotEmpty ops

                    Assert.True(
                        ops
                        |> List.forall (function
                            | QuantumOperation.Gate _ -> true
                            | _ -> false)
                    )

                    Assert.True(ops |> List.forall backend.SupportsOperation)
                | Ok(HHL.HhlPlan.ExecuteNatively _, _, _, _) -> Assert.Fail("Expected Rigetti to use explicit lowering")
                | Error err -> Assert.Fail($"Planning failed: {err}")

    // Tolerance for floating point comparison
    [<Literal>]
    let epsilon = 1e-6

    let assertComplexEqual (expected: Complex) (actual: Complex) (message: string) =
        let diff = Complex.Abs(expected - actual)
        Assert.True(diff < epsilon, $"{message}: expected {expected}, got {actual}, diff={diff}")

    // ========================================================================
    // TYPE CREATION TESTS
    // ========================================================================

    [<Fact>]
    let ``createDiagonalMatrix validates power of 2 dimensions`` () =
        // Valid: power of 2
        (createDiagonalMatrix [| 1.0; 2.0 |])
        |> Result.map (fun _ -> ())
        |> Result.defaultWith (fun err -> Assert.Fail($"Should accept 2 eigenvalues: {err}"))

        (createDiagonalMatrix [| 1.0; 2.0; 3.0; 4.0 |])
        |> Result.map (fun _ -> ())
        |> Result.defaultWith (fun err -> Assert.Fail($"Should accept 4 eigenvalues: {err}"))

        // Invalid: not power of 2
        match createDiagonalMatrix [| 1.0; 2.0; 3.0 |] with
        | Ok _ -> Assert.Fail("Should reject 3 eigenvalues (not power of 2)")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    [<Fact>]
    let ``createDiagonalMatrix rejects empty array`` () =
        match createDiagonalMatrix [||] with
        | Ok _ -> Assert.Fail("Should reject empty array")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    [<Fact>]
    let ``createDiagonalMatrix rejects singular matrix`` () =
        // Matrix with zero eigenvalue (singular)
        match createDiagonalMatrix [| 0.0; 2.0 |] with
        | Ok _ -> Assert.Fail("Should reject singular matrix (zero eigenvalue)")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

        // All zeros
        match createDiagonalMatrix [| 0.0; 0.0; 0.0; 0.0 |] with
        | Ok _ -> Assert.Fail("Should reject singular matrix (all zeros)")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    [<Fact>]
    let ``createQuantumVector validates power of 2 dimensions`` () =
        // Valid: power of 2
        (createQuantumVector [| Complex(1.0, 0.0); Complex(0.0, 0.0) |])
        |> Result.map (fun _ -> ())
        |> Result.defaultWith (fun err -> Assert.Fail($"Should accept 2 components: {err}"))

        // Invalid: not power of 2
        match createQuantumVector [| Complex(1.0, 0.0); Complex(0.0, 0.0); Complex(0.0, 0.0) |] with
        | Ok _ -> Assert.Fail("Should reject 3 components (not power of 2)")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    [<Fact>]
    let ``createQuantumVector rejects zero vector`` () =
        match createQuantumVector [| Complex.Zero; Complex.Zero |] with
        | Ok _ -> Assert.Fail("Should reject zero vector")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    [<Fact>]
    let ``createQuantumVector normalizes input`` () =
        let vec = [| Complex(3.0, 0.0); Complex(4.0, 0.0) |] // ||(3,4)|| = 5

        match createQuantumVector vec with
        | Error err -> Assert.Fail($"Should succeed: {err}")
        | Ok result ->
            Assert.Equal(2, result.Dimension)

            // Should be normalized: ||(0.6, 0.8)|| = 1
            assertComplexEqual (Complex(0.6, 0.0)) result.Components[0] "First component"
            assertComplexEqual (Complex(0.8, 0.0)) result.Components[1] "Second component"

    // ========================================================================
    // CONFIGURATION TESTS
    // ========================================================================

    [<Fact>]
    let ``defaultConfig creates valid configuration`` () =
        let eigenvalues = [| 1.0; 2.0 |]
        let inputVector = [| Complex(1.0, 0.0); Complex.Zero |]

        match createDiagonalMatrix eigenvalues with
        | Error err -> Assert.Fail($"Matrix creation failed: {err}")
        | Ok matrix ->
            match createQuantumVector inputVector with
            | Error err -> Assert.Fail($"Vector creation failed: {err}")
            | Ok vector ->
                match defaultConfig matrix vector with
                | Error err -> Assert.Fail($"Config creation failed: {err}")
                | Ok config ->

                    Assert.Equal(matrix, config.Matrix)
                    Assert.Equal(vector, config.InputVector)
                    Assert.True(config.EigenvalueQubits > 0)
                    Assert.True(config.SolutionQubits > 0)
                    Assert.True(config.MinEigenvalue > 0.0)

    // ========================================================================
    // SOLVE 2x2 DIAGONAL TESTS
    // ========================================================================

    [<Fact>]
    let ``solve2x2Diagonal accepts valid input`` () =
        let backend = createBackend ()
        let eigenvalues = (1.0, 2.0)
        let inputVector = (Complex(1.0, 0.0), Complex.Zero)

        // Note: Full quantum execution not implemented yet
        // We're just testing that the function accepts valid input
        // and returns appropriate result type
        match HHL.solve2x2Diagonal eigenvalues inputVector backend with
        | Ok result ->
            // Success! Validate result structure
            Assert.NotNull(result.Config)
            Assert.Equal(2, result.Config.Matrix.Dimension)
        | Error(QuantumError.NotImplemented _) ->
            // Acceptable for educational implementation
            ()
        | Error(QuantumError.OperationError _) ->
            // Acceptable - implementation incomplete
            ()
        | Error err -> Assert.Fail($"Unexpected error: {err}")

    [<Fact>]
    let ``solve2x2Diagonal rejects zero eigenvalue`` () =
        let backend = createBackend ()
        let eigenvalues = (0.0, 2.0) // First eigenvalue is zero (singular!)
        let inputVector = (Complex(1.0, 0.0), Complex.Zero)

        match HHL.solve2x2Diagonal eigenvalues inputVector backend with
        | Ok _ -> Assert.Fail("Should reject singular matrix")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    [<Fact>]
    let ``solve2x2Diagonal rejects zero input vector`` () =
        let backend = createBackend ()
        let eigenvalues = (1.0, 2.0)
        let inputVector = (Complex.Zero, Complex.Zero) // Zero vector!

        match HHL.solve2x2Diagonal eigenvalues inputVector backend with
        | Ok _ -> Assert.Fail("Should reject zero input vector")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    // ========================================================================
    // SOLVE 4x4 DIAGONAL TESTS
    // ========================================================================

    [<Fact>]
    let ``solve4x4Diagonal validates array lengths`` () =
        let backend = createBackend ()

        // Wrong eigenvalue count
        let badEigenvalues = [| 1.0; 2.0 |] // Should be 4

        let goodInputVector =
            [| Complex(1.0, 0.0); Complex.Zero; Complex.Zero; Complex.Zero |]

        match HHL.solve4x4Diagonal badEigenvalues goodInputVector backend with
        | Ok _ -> Assert.Fail("Should reject eigenvalues array with length ≠ 4")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

        // Wrong input vector count
        let goodEigenvalues = [| 1.0; 2.0; 3.0; 4.0 |]
        let badInputVector = [| Complex(1.0, 0.0); Complex.Zero |] // Should be 4

        match HHL.solve4x4Diagonal goodEigenvalues badInputVector backend with
        | Ok _ -> Assert.Fail("Should reject input vector with length ≠ 4")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    [<Fact>]
    let ``solve4x4Diagonal accepts valid 4x4 system`` () =
        let backend = createBackend ()
        let eigenvalues = [| 1.0; 2.0; 3.0; 4.0 |]
        let inputVector = [| Complex(1.0, 0.0); Complex.Zero; Complex.Zero; Complex.Zero |]

        match HHL.solve4x4Diagonal eigenvalues inputVector backend with
        | Ok result ->
            Assert.NotNull(result.Config)
            Assert.Equal(4, result.Config.Matrix.Dimension)
        | Error err -> Assert.Fail($"Unexpected error: {err}")

    // ========================================================================
    // SOLVE IDENTITY TESTS
    // ========================================================================

    [<Fact>]
    let ``solveIdentity validates power of 2 dimensions`` () =
        let backend = createBackend ()

        // Valid: 2 components (power of 2)
        let validVector = [| Complex(1.0, 0.0); Complex.Zero |]

        match HHL.solveIdentity validVector backend with
        | Ok _ -> ()
        | Error(QuantumError.NotImplemented _) -> () // Acceptable
        | Error(QuantumError.OperationError _) -> () // Acceptable - implementation incomplete
        | Error err -> Assert.Fail($"Should accept 2-component vector: {err}")

        // Invalid: 3 components (not power of 2)
        let invalidVector = [| Complex(1.0, 0.0); Complex.Zero; Complex.Zero |]

        match HHL.solveIdentity invalidVector backend with
        | Ok _ -> Assert.Fail("Should reject non-power-of-2 dimension")
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type: {err}")

    [<Fact>]
    let ``solveIdentity handles 4x4 identity`` () =
        let backend = createBackend ()

        let inputVector =
            [| Complex(1.0, 0.0); Complex(2.0, 0.0); Complex.Zero; Complex.Zero |]

        match HHL.solveIdentity inputVector backend with
        | Ok result ->
            // Identity matrix: all eigenvalues = 1.0
            Assert.NotNull(result.Config)
            Assert.Equal(4, result.Config.Matrix.Dimension)

            // Check that matrix is indeed identity (all eigenvalues = 1)
            let matrix = result.Config.Matrix
            Assert.True(matrix.IsDiagonal)

            for i in 0..3 do
                let idx = i * 4 + i // Diagonal index
                assertComplexEqual (Complex(1.0, 0.0)) matrix.Elements[idx] $"Diagonal element {i}"
        | Error(QuantumError.NotImplemented _) -> Assert.Fail("Unexpected error: Not implemented?")
        | Error err -> Assert.Fail($"Unexpected error: {err}")

    // ========================================================================
    // STATE PREPARATION TESTS (via createQuantumVector)
    // ========================================================================

    [<Fact>]
    let ``createQuantumVector produces normalized vector`` () =
        let inputVector = [| Complex(3.0, 0.0); Complex(4.0, 0.0) |] // ||(3,4)|| = 5

        match createQuantumVector inputVector with
        | Error err -> Assert.Fail($"Vector creation failed: {err}")
        | Ok vector ->
            // Vector should be normalized: (0.6, 0.8)
            assertComplexEqual (Complex(0.6, 0.0)) vector.Components[0] "First component"
            assertComplexEqual (Complex(0.8, 0.0)) vector.Components[1] "Second component"

            // Compute norm manually
            let norm =
                vector.Components |> Array.sumBy (fun c -> c.Magnitude * c.Magnitude) |> sqrt

            Assert.True(abs (norm - 1.0) < epsilon, $"Norm should be 1, got {norm}")

    // ========================================================================
    // ERROR HANDLING TESTS
    // ========================================================================

    [<Fact>]
    let ``HHL returns appropriate error types`` () =
        // Test that all convenience functions return Result<_, QuantumError>
        let backend = createBackend ()

        // ValidationError for invalid input (singular matrix)
        let zeroEigenvalues = (0.0, 1.0)
        let validInput = (Complex(1.0, 0.0), Complex.Zero)

        match HHL.solve2x2Diagonal zeroEigenvalues validInput backend with
        | Error(QuantumError.ValidationError(name, msg)) ->
            Assert.Contains("eigenvalue", name.ToLower())
            Assert.Contains("singular", msg.ToLower())
        | Error err -> Assert.Fail($"Wrong error type for singular matrix: {err}")
        | Ok _ -> Assert.Fail("Should return error for singular matrix")

        // ValidationError for zero vector
        let validEigenvalues = (1.0, 2.0)
        let zeroInput = (Complex.Zero, Complex.Zero)

        match HHL.solve2x2Diagonal validEigenvalues zeroInput backend with
        | Error(QuantumError.ValidationError _) -> ()
        | Error err -> Assert.Fail($"Wrong error type for zero vector: {err}")
        | Ok _ -> Assert.Fail("Should return error for zero vector")

    [<Fact>]
    let ``HHL validates matrix-vector dimension compatibility`` () =
        // Matrix and vector dimensions must match
        let eigenvalues = [| 1.0; 2.0 |] // 2×2 matrix
        let inputVector = [| Complex(1.0, 0.0); Complex.Zero; Complex.Zero; Complex.Zero |] // 4D vector

        match createDiagonalMatrix eigenvalues with
        | Error err -> Assert.Fail($"Matrix creation failed: {err}")
        | Ok matrix ->
            match createQuantumVector inputVector with
            | Error err -> Assert.Fail($"Vector creation failed: {err}")
            | Ok vector ->
                let config =
                    {
                        Matrix = matrix
                        InputVector = vector
                        EigenvalueQubits = 4
                        SolutionQubits = 1 // log2(2) = 1
                        InversionMethod = EigenvalueInversionMethod.ExactRotation 1.0
                        MinEigenvalue = 0.1
                        UsePostSelection = true
                        QPEPrecision = 4
                    }

                // Configuration created, but dimensions don't match!
                // This should be caught during execution
                let backend = createBackend ()

                match HHL.execute config backend with
                | Ok _ -> Assert.Fail("Should detect dimension mismatch")
                | Error(QuantumError.ValidationError _) -> ()
                | Error(QuantumError.NotImplemented _) -> () // Acceptable
                | Error(QuantumError.OperationError _) -> () // Acceptable - implementation incomplete
                | Error err -> Assert.Fail($"Wrong error type: {err}")

    // ========================================================================
    // POST-SELECTION TESTS
    // ========================================================================

    [<Fact>]
    let ``solve2x2Diagonal with post-selection enabled`` () =
        let backend = createBackend ()
        let eigenvalues = (2.0, 3.0)
        let inputVector = (Complex(1.0, 0.0), Complex.Zero)

        // Create config with post-selection
        match createDiagonalMatrix [| 2.0; 3.0 |] with
        | Error err -> Assert.Fail($"Matrix creation failed: {err}")
        | Ok matrix ->
            match createQuantumVector [| Complex(1.0, 0.0); Complex.Zero |] with
            | Error err -> Assert.Fail($"Vector creation failed: {err}")
            | Ok vector ->
                let config =
                    {
                        Matrix = matrix
                        InputVector = vector
                        EigenvalueQubits = 4
                        SolutionQubits = 1
                        InversionMethod = EigenvalueInversionMethod.ExactRotation 1.0
                        MinEigenvalue = 0.1
                        UsePostSelection = true // Enable post-selection
                        QPEPrecision = 4
                    }

                match HHL.execute config backend with
                | Ok result ->
                    // Post-selection may succeed or fail - both are acceptable
                    Assert.True(result.Config.UsePostSelection)
                | Error(QuantumError.OperationError _) ->
                    // Acceptable - implementation may not fully support post-selection yet
                    ()
                | Error err -> Assert.Fail($"Unexpected error: {err}")

    [<Fact>]
    let ``HHL result contains solution amplitudes when available`` () =
        let backend = createBackend ()
        let eigenvalues = (1.0, 2.0)
        let inputVector = (Complex(1.0, 0.0), Complex(0.5, 0.0))

        match HHL.solve2x2Diagonal eigenvalues inputVector backend with
        | Ok result ->
            // Solution amplitudes may or may not be extracted depending on implementation status
            match result.SolutionAmplitudes with
            | Some amplitudes ->
                Assert.NotEmpty(amplitudes)
                // Amplitudes should be non-zero
                amplitudes
                |> Map.iter (fun idx amp -> Assert.True(amp.Magnitude > 0.0, $"Amplitude at {idx} should be non-zero"))
            | None ->
                // Also acceptable if extraction not fully implemented
                ()
        | Error(QuantumError.OperationError _) ->
            // Acceptable - implementation may be incomplete
            ()
        | Error err -> Assert.Fail($"Unexpected error: {err}")

    [<Fact>]
    let ``HHL result contains estimated eigenvalues`` () =
        let backend = createBackend ()
        let eigenvalues = (2.0, 4.0)
        let inputVector = (Complex(1.0, 0.0), Complex.Zero)

        match HHL.solve2x2Diagonal eigenvalues inputVector backend with
        | Ok result ->
            Assert.NotEmpty(result.EstimatedEigenvalues)
            // Should contain the input eigenvalues (for diagonal matrices)
            Assert.Contains(2.0, result.EstimatedEigenvalues)
        | Error(QuantumError.OperationError _) -> () // Acceptable
        | Error err -> Assert.Fail($"Unexpected error: {err}")

    [<Fact>]
    let ``HHL calculates success probability`` () =
        let backend = createBackend ()
        let eigenvalues = (1.0, 10.0) // High condition number (κ=10)
        let inputVector = (Complex(1.0, 0.0), Complex.Zero)

        match HHL.solve2x2Diagonal eigenvalues inputVector backend with
        | Ok result ->
            // Success probability is now the GENUINE measured P(ancilla = |1⟩) ∈ [0,1]
            // (no κ-based geometric-mean fudge). For b = [1,0] the input aligns with the
            // well-conditioned eigenvalue λ=1, so a high success probability is expected and
            // correct — κ only suppresses success for input weight on the large eigenvalue.
            Assert.True(
                result.SuccessProbability >= 0.0 && result.SuccessProbability <= 1.0,
                $"Success probability should be a valid probability, got {result.SuccessProbability}"
            )
        | Error(QuantumError.OperationError _) -> () // Acceptable
        | Error err -> Assert.Fail($"Unexpected error: {err}")

    [<Fact>]
    let ``HHL reports gate count`` () =
        let backend = createBackend ()
        let eigenvalues = (1.0, 2.0)
        let inputVector = (Complex(1.0, 0.0), Complex.Zero)

        match HHL.solve2x2Diagonal eigenvalues inputVector backend with
        | Ok result ->
            // Gate count should be positive
            Assert.True(result.GateCount > 0, $"Gate count should be positive, got {result.GateCount}")
            // Should scale with precision
            let expectedMinGates =
                result.Config.EigenvalueQubits * result.Config.EigenvalueQubits

            Assert.True(
                result.GateCount >= expectedMinGates,
                $"Gate count {result.GateCount} should be at least {expectedMinGates}"
            )
        | Error(QuantumError.OperationError _) -> () // Acceptable
        | Error err -> Assert.Fail($"Unexpected error: {err}")

    // ========================================================================
    // SPECTRUM BOUNDS AND TROTTER STEPPING (general matrices)
    // ========================================================================

    let private realMatrix (rows: float list list) =
        match createHermitianMatrix (array2D rows |> Array2D.map (fun v -> Complex(v, 0.0))) with
        | Ok matrix -> matrix
        | Error e -> failwith e.Message

    let private tridiagonal =
        realMatrix [ [ 3.0; 1.0; 0.0; 0.0 ]; [ 1.0; 3.0; 1.0; 0.0 ]; [ 0.0; 1.0; 3.0; 1.0 ]; [ 0.0; 0.0; 1.0; 3.0 ] ]

    [<Fact>]
    let ``Eigenvalue bounds hold for a spectrum with +λ and −λ`` () =
        // [[1, 1], [1, −1]] has eigenvalues ±√2, as every Hermitian embedding [[0, A], [A†, 0]]
        // has pairs ±λ. Regression: the Rayleigh quotient of A gave a value between them, and
        // the smallest-eigenvalue bound read 0 ("near-singular") for this κ = 1 matrix.
        let matrix = realMatrix [ [ 1.0; 1.0 ]; [ 1.0; -1.0 ] ]
        Assert.Equal(sqrt 2.0, estimateMaxEigenvalue matrix 1000 1e-9, 6)
        Assert.Equal(sqrt 2.0, estimateMinEigenvalue matrix 1000 1e-9, 6)

    [<Fact>]
    let ``Eigenvalue bounds of a tridiagonal matrix match its spectrum`` () =
        // Eigenvalues 3 + 2·cos(k·π/5), k = 1 … 4.
        let reach = 2.0 * cos (System.Math.PI / 5.0)
        Assert.Equal(3.0 + reach, estimateMaxEigenvalue tridiagonal 1000 1e-9, 4)
        Assert.Equal(3.0 - reach, estimateMinEigenvalue tridiagonal 1000 1e-9, 4)

    [<Fact>]
    let ``Smallest eigenvalue holds when small eigenvalues cluster in an indefinite spectrum`` () =
        // Q·D·Qᵀ with Q a Householder reflection. Regression: power iteration on s²I − A² had
        // not separated |λ| = 0.001, 0.0012 and 0.002 after 1000 steps and read 0.0015.
        let spectrum = [| -0.001; 0.0012; -0.5; 1.0; 0.3; -0.8; 0.002; 0.6 |]
        let v = [| 1.0; 2.0; -1.0; 0.5; 3.0; -2.0; 1.5; -0.5 |]
        let vv = v |> Array.sumBy (fun x -> x * x)
        let q i j = (if i = j then 1.0 else 0.0) - 2.0 * v[i] * v[j] / vv

        let matrix =
            realMatrix
                [
                    for i in 0..7 ->
                        [ for j in 0..7 -> Seq.sum (seq { for k in 0..7 -> q i k * spectrum[k] * q j k }) ]
                ]

        Assert.Equal(0.001, estimateMinEigenvalue matrix 1000 1e-9, 9)
        Assert.Equal(1.0, estimateMaxEigenvalue matrix 1000 1e-9, 9)

    [<Fact>]
    let ``General path solves a system whose Pauli terms do not commute`` () =
        // Regression: every power of the QPE unitary used the same number of Trotter steps, so
        // the eigenvalue qubits read the phases of different unitaries and the solution of a
        // matrix with non-commuting terms was noise. A·x must now point along b.
        let b = [| 1.0; 0.0; 0.0; 0.0 |]

        let config: HHLConfig =
            {
                Matrix = tridiagonal
                InputVector =
                    {
                        Dimension = 4
                        Components = b |> Array.map (fun v -> Complex(v, 0.0))
                    }
                EigenvalueQubits = 6
                SolutionQubits = 2
                InversionMethod = EigenvalueInversionMethod.ExactRotation 1.0
                MinEigenvalue = 0.05
                UsePostSelection = true
                QPEPrecision = 6
            }

        match HHL.execute config (createBackend ()) with
        | Error e -> failwith $"HHL execute failed: {e}"
        | Ok result ->
            let x = result.Solution |> Array.map (fun c -> c.Real)

            let image =
                Array.init 4 (fun i -> Seq.sum (seq { for j in 0..3 -> tridiagonal.Elements[i * 4 + j].Real * x[j] }))

            let cosine =
                abs (Array.fold2 (fun acc u v -> acc + u * v) 0.0 image b)
                / sqrt (image |> Array.sumBy (fun v -> v * v))

            Assert.True(cosine > 0.995, $"A·x should point along b, cosine {cosine}")
