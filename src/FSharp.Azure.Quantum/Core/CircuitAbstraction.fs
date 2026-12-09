namespace FSharp.Azure.Quantum.Core

open System
open FSharp.Azure.Quantum

/// Unified circuit abstraction for all quantum backends
///
/// This module provides:
/// - ICircuit interface: Common abstraction for all circuit types
/// - CircuitAdapter: Conversion functions between circuit formats
///
/// Design rationale:
/// - Backends (IonQ, Rigetti, Local) require different circuit formats
/// - Rather than forcing one format, we use adapters for conversion
/// - ICircuit provides a minimal common interface
/// - Type-safe conversions preserve circuit structure
module CircuitAbstraction =

    open FSharp.Azure.Quantum
    open FSharp.Azure.Quantum.Core.QaoaCircuit

    // ============================================================================
    // COMMON CIRCUIT INTERFACE
    // ============================================================================

    /// Common interface for all circuit types
    ///
    /// Provides minimal abstraction that all backends understand.
    /// Specific circuit types (QaoaCircuit, IonQCircuit, etc.) can implement this.
    type ICircuit =
        /// Number of qubits in the circuit
        abstract member NumQubits: int

        /// Description of the circuit (for debugging/logging)
        abstract member Description: string

    // ============================================================================
    // CIRCUIT WRAPPERS - Make existing types implement ICircuit
    // ============================================================================

    /// Wrapper for CircuitBuilder.Circuit to implement ICircuit
    type CircuitWrapper(circuit: CircuitBuilder.Circuit) =
        interface ICircuit with
            member _.NumQubits = circuit.QubitCount

            member _.Description =
                $"Circuit with %d{circuit.QubitCount} qubits and %d{circuit.Gates.Length} gates"

        member _.Circuit = circuit

    /// Wrapper for QaoaCircuit to implement ICircuit
    type QaoaCircuitWrapper(circuit: QaoaCircuit) =
        interface ICircuit with
            member _.NumQubits = circuit.NumQubits

            member _.Description =
                $"QAOA circuit with %d{circuit.NumQubits} qubits, %d{circuit.Layers.Length} layers"

        member _.QaoaCircuit = circuit

    // ============================================================================
    // CIRCUIT ADAPTER - Convert between formats
    // ============================================================================

    /// Adapter module for converting between circuit formats
    ///
    /// Conversion functions maintain circuit semantics while adapting to
    /// backend-specific requirements (gate sets, JSON formats, etc.)
    module CircuitAdapter =

        // ========================================================================
        // HELPER: Gate conversion from CircuitBuilder to QAOA format
        // ========================================================================

        /// Convert CircuitBuilder.Gate to QaoaCircuit.QuantumGate
        ///
        /// Note: Some gates require decomposition into multiple QAOA gates,
        /// so each convertible gate maps to a gate sequence (Ok [...]).
        /// Gates that have no QAOA representation (MCZ, Reset, Conditional)
        /// return Error with the reason, so conversion is total and callers
        /// (e.g. circuitToQaoaCircuit) can propagate a proper Error instead
        /// of crashing.
        let private circuitBuilderGateToQaoaGate (gate: CircuitBuilder.Gate) : Result<QuantumGate list, string> =
            match gate with
            | CircuitBuilder.H q -> Ok [ QuantumGate.H q ]
            | CircuitBuilder.X q -> Ok [ QuantumGate.RX(q, Math.PI) ] // X = RX(π)
            | CircuitBuilder.Y q -> Ok [ QuantumGate.RY(q, Math.PI) ] // Y = RY(π)
            | CircuitBuilder.Z q -> Ok [ QuantumGate.RZ(q, Math.PI) ] // Z = RZ(π)
            | CircuitBuilder.RX(q, angle) -> Ok [ QuantumGate.RX(q, angle) ]
            | CircuitBuilder.RY(q, angle) -> Ok [ QuantumGate.RY(q, angle) ]
            | CircuitBuilder.RZ(q, angle) -> Ok [ QuantumGate.RZ(q, angle) ]
            | CircuitBuilder.U3(q, theta, phi, lambda) ->
                // U3(θ,φ,λ) = RZ(φ) RY(θ) RZ(λ) decomposition
                Ok [ QuantumGate.RZ(q, lambda); QuantumGate.RY(q, theta); QuantumGate.RZ(q, phi) ]
            | CircuitBuilder.CNOT(c, t) -> Ok [ QuantumGate.CNOT(c, t) ]
            | CircuitBuilder.CZ(c, t) ->
                // CZ = H(target) CNOT(c,t) H(target)
                Ok [ QuantumGate.H t; QuantumGate.CNOT(c, t); QuantumGate.H t ]
            | CircuitBuilder.SWAP(q1, q2) ->
                // SWAP = CNOT(q1,q2) CNOT(q2,q1) CNOT(q1,q2)
                Ok [ QuantumGate.CNOT(q1, q2); QuantumGate.CNOT(q2, q1); QuantumGate.CNOT(q1, q2) ]
            | CircuitBuilder.RZZ(q1, q2, angle) ->
                // RZZ(θ) = CNOT(q1,q2) · RZ_q2(θ) · CNOT(q1,q2)
                Ok
                    [
                        QuantumGate.CNOT(q1, q2)
                        QuantumGate.RZ(q2, angle)
                        QuantumGate.CNOT(q1, q2)
                    ]
            | CircuitBuilder.RXX(q1, q2, angle) ->
                // RXX(θ) = (H⊗H) · RZZ(θ) · (H⊗H)
                Ok
                    [
                        QuantumGate.H q1
                        QuantumGate.H q2
                        QuantumGate.CNOT(q1, q2)
                        QuantumGate.RZ(q2, angle)
                        QuantumGate.CNOT(q1, q2)
                        QuantumGate.H q1
                        QuantumGate.H q2
                    ]
            | CircuitBuilder.RYY(q1, q2, angle) ->
                // RYY(θ) = (RX(π/2)⊗RX(π/2)) · RZZ(θ) · (RX(-π/2)⊗RX(-π/2))
                Ok
                    [
                        QuantumGate.RX(q1, -Math.PI / 2.0)
                        QuantumGate.RX(q2, -Math.PI / 2.0)
                        QuantumGate.CNOT(q1, q2)
                        QuantumGate.RZ(q2, angle)
                        QuantumGate.CNOT(q1, q2)
                        QuantumGate.RX(q1, Math.PI / 2.0)
                        QuantumGate.RX(q2, Math.PI / 2.0)
                    ]
            | CircuitBuilder.CCX(c1, c2, t) ->
                // Toffoli (CCX) decomposition using 6 CNOTs + T gates (Barenco decomposition)
                // Reference: Nielsen & Chuang, p. 182
                // Simplified version using H + CNOT + RZ for QAOA compatibility
                Ok
                    [
                        QuantumGate.H t
                        QuantumGate.CNOT(c2, t)
                        QuantumGate.RZ(t, -Math.PI / 4.0) // T† gate
                        QuantumGate.CNOT(c1, t)
                        QuantumGate.RZ(t, Math.PI / 4.0) // T gate
                        QuantumGate.CNOT(c2, t)
                        QuantumGate.RZ(t, -Math.PI / 4.0) // T† gate
                        QuantumGate.CNOT(c1, t)
                        QuantumGate.RZ(c2, Math.PI / 4.0) // T gate on c2
                        QuantumGate.RZ(t, Math.PI / 4.0) // T gate on target
                        QuantumGate.H t
                        QuantumGate.CNOT(c1, c2)
                        QuantumGate.RZ(c2, -Math.PI / 4.0) // T† gate on c2
                        QuantumGate.CNOT(c1, c2)
                        QuantumGate.RZ(c1, Math.PI / 4.0) // T gate on c1
                    ]
            | CircuitBuilder.S q ->
                // S = P(π/2) = diag(1, i)
                // Note: S ≠ RZ(π/2)! They differ by global phase e^(-iπ/4)
                // For QAOA simulation: Use RZ but add phase correction if needed
                Ok [ QuantumGate.RZ(q, Math.PI / 2.0) ]
            | CircuitBuilder.T q ->
                // T = P(π/4) = diag(1, e^(iπ/4))
                // Note: T ≠ RZ(π/4)! They differ by global phase e^(-iπ/8)
                Ok [ QuantumGate.RZ(q, Math.PI / 4.0) ]
            | CircuitBuilder.SDG q -> Ok [ QuantumGate.RZ(q, -Math.PI / 2.0) ]
            | CircuitBuilder.TDG q -> Ok [ QuantumGate.RZ(q, -Math.PI / 4.0) ]
            | CircuitBuilder.P(q, theta) ->
                // P(θ) = diag(1, e^(iθ)) - phase gate
                // Note: P(θ) and RZ(θ) differ by global phase e^(-iθ/2)
                // RZ(θ) = e^(-iθ/2) * P(θ), so P(θ) = e^(iθ/2) * RZ(θ)
                //
                // For QAOA simulation: Use RZ(θ) approximation
                // Global phase doesn't affect measurement outcomes in QAOA,
                // so this approximation is correct for optimization purposes
                // (but DOES affect controlled operations and interference patterns).
                Ok [ QuantumGate.RZ(q, theta) ]
            | CircuitBuilder.CP(c, t, theta) ->
                // CP(θ) = Controlled-P(θ) = diag(1, 1, 1, e^(iθ))
                // Standard decomposition using CNOT and RZ gates
                // Reference: Nielsen & Chuang, Section 4.3
                let halfTheta = theta / 2.0

                Ok
                    [
                        QuantumGate.RZ(c, halfTheta)
                        QuantumGate.RZ(t, halfTheta)
                        QuantumGate.CNOT(c, t)
                        QuantumGate.RZ(t, -halfTheta)
                        QuantumGate.CNOT(c, t)
                    ]
            | CircuitBuilder.CRX(c, t, angle) ->
                // CRX(θ) = Controlled-RX(θ) decomposition
                // Reference: Nielsen & Chuang
                let halfAngle = angle / 2.0

                Ok
                    [
                        QuantumGate.RX(t, halfAngle)
                        QuantumGate.CNOT(c, t)
                        QuantumGate.RX(t, -halfAngle)
                        QuantumGate.CNOT(c, t)
                    ]
            | CircuitBuilder.CRY(c, t, angle) ->
                // CRY(θ) = Controlled-RY(θ) decomposition
                let halfAngle = angle / 2.0

                Ok
                    [
                        QuantumGate.RY(t, halfAngle)
                        QuantumGate.CNOT(c, t)
                        QuantumGate.RY(t, -halfAngle)
                        QuantumGate.CNOT(c, t)
                    ]
            | CircuitBuilder.CRZ(c, t, angle) ->
                // CRZ(θ) = Controlled-RZ(θ) decomposition
                let halfAngle = angle / 2.0

                Ok
                    [
                        QuantumGate.RZ(t, halfAngle)
                        QuantumGate.CNOT(c, t)
                        QuantumGate.RZ(t, -halfAngle)
                        QuantumGate.CNOT(c, t)
                    ]
            | CircuitBuilder.MCZ _ ->
                // Multi-controlled Z gate - not directly supported in QAOA
                // MCZ gates are primarily used in Grover's algorithm via LocalBackend
                Error
                    "MCZ (multi-controlled Z) gate cannot be converted to QAOA gates. Use LocalBackend for Grover's algorithm."
            | CircuitBuilder.Measure _ ->
                // Measurements are handled separately by the backend
                // Don't include in gate sequence
                Ok []
            | CircuitBuilder.Reset _ -> Error "Reset gate cannot be converted to QAOA gates (not unitary)"
            | CircuitBuilder.Conditional _ ->
                Error
                    "Conditional gates cannot be converted to QAOA gates (QAOA circuits have no classical control flow)"
            | CircuitBuilder.Barrier _ ->
                // Barrier is a synchronization directive with no physical effect
                Ok []

        // ========================================================================
        // CONVERSION: CircuitBuilder.Circuit → QaoaCircuit
        // ========================================================================

        /// Convert CircuitBuilder.Circuit to QaoaCircuit
        ///
        /// This is a best-effort conversion for general circuits.
        /// QAOA circuits have a specific structure (Hamiltonian layers),
        /// so not all circuits can be represented as valid QAOA.
        ///
        /// Returns Error if circuit cannot be converted.
        let circuitToQaoaCircuit (circuit: CircuitBuilder.Circuit) : Result<QaoaCircuit, QuantumError> =
            // Convert gates, collecting decomposed sequences or per-gate conversion errors
            let gateResults = circuit.Gates |> List.rev |> List.map circuitBuilderGateToQaoaGate

            let conversionErrors =
                gateResults
                |> List.choose (function
                    | Error reason -> Some reason
                    | Ok _ -> None)

            if not conversionErrors.IsEmpty then
                let details = conversionErrors |> List.distinct |> String.concat "; "

                Error(
                    QuantumError.OperationError(
                        "Circuit conversion",
                        $"Failed to convert %d{conversionErrors.Length} gate(s) from CircuitBuilder to QAOA format: %s{details}"
                    )
                )
            else
                let convertedGates =
                    gateResults
                    |> List.collect (function
                        | Ok gates -> gates
                        | Error _ -> [])
                // Create placeholder Hamiltonians (for general circuits, these are empty)
                let problemHamiltonian: ProblemHamiltonian =
                    {
                        NumQubits = circuit.QubitCount
                        Terms = [||]
                    }

                let mixerHamiltonian = MixerHamiltonian.create circuit.QubitCount

                // Create single "layer" with all gates (non-standard QAOA structure)
                let layer =
                    {
                        CostGates = [||]
                        MixerGates = convertedGates |> Array.ofList
                        Gamma = 0.0
                        Beta = 0.0
                    }

                Ok
                    {
                        NumQubits = circuit.QubitCount
                        InitialStateGates = [||] // Gates are in layer instead
                        Layers = [| layer |]
                        ProblemHamiltonian = problemHamiltonian
                        MixerHamiltonian = mixerHamiltonian
                    }

        // ========================================================================
        // CONVERSION: QaoaCircuit → CircuitBuilder.Circuit
        // ========================================================================

        /// Convert QAOA QuantumGate to CircuitBuilder.Gate list
        /// Returns a list because some gates (e.g., RZZ) decompose into multiple gates
        let private qaoaGateToCircuitBuilderGates (gate: QuantumGate) : CircuitBuilder.Gate list =
            match gate with
            | QuantumGate.H q -> [ CircuitBuilder.H q ]
            | QuantumGate.RX(q, angle) -> [ CircuitBuilder.RX(q, angle) ]
            | QuantumGate.RY(q, angle) -> [ CircuitBuilder.RY(q, angle) ]
            | QuantumGate.RZ(q, angle) -> [ CircuitBuilder.RZ(q, angle) ]
            | QuantumGate.CNOT(c, t) -> [ CircuitBuilder.CNOT(c, t) ]
            | QuantumGate.RZZ(q1, q2, angle) ->
                // RZZ(θ) = CNOT(q1,q2) · RZ(q2, θ) · CNOT(q1,q2)
                [
                    CircuitBuilder.CNOT(q1, q2)
                    CircuitBuilder.RZ(q2, angle)
                    CircuitBuilder.CNOT(q1, q2)
                ]

        /// Convert QaoaCircuit to CircuitBuilder.Circuit
        ///
        /// Flattens QAOA layer structure into sequential gates: initial state, then per
        /// layer the cost gates followed by the mixer gates. Like every CircuitBuilder.Circuit,
        /// the result stores Gates most-recent-first; CircuitBuilder.getGates returns
        /// program order.
        let qaoaCircuitToCircuit (qaoa: QaoaCircuit) : CircuitBuilder.Circuit =
            // Convert initial state gates
            let initialGates =
                qaoa.InitialStateGates
                |> Array.toList
                |> List.collect qaoaGateToCircuitBuilderGates

            // Convert all layer gates (cost + mixer) in sequence
            let layerGates =
                qaoa.Layers
                |> Array.collect (fun layer -> Array.append layer.CostGates layer.MixerGates)
                |> Array.toList
                |> List.collect qaoaGateToCircuitBuilderGates

            // Program order, reversed into the most-recent-first storage order
            let programOrder = initialGates @ layerGates

            {
                QubitCount = qaoa.NumQubits
                Gates = List.rev programOrder
            }

        // ========================================================================
        // CONVERSION: CircuitBuilder.Gate → Backend-specific formats
        // ========================================================================

        /// Convert CircuitBuilder.Gate to IonQ gate format
        let private circuitBuilderGateToIonQGate (gate: CircuitBuilder.Gate) : IonQBackend.IonQGate option =
            match gate with
            // Single-qubit gates
            | CircuitBuilder.H q -> Some(IonQBackend.SingleQubit("h", q))
            | CircuitBuilder.X q -> Some(IonQBackend.SingleQubit("x", q))
            | CircuitBuilder.Y q -> Some(IonQBackend.SingleQubit("y", q))
            | CircuitBuilder.Z q -> Some(IonQBackend.SingleQubit("z", q))
            | CircuitBuilder.S q -> Some(IonQBackend.SingleQubit("s", q))
            | CircuitBuilder.T q -> Some(IonQBackend.SingleQubit("t", q))

            // Rotation gates
            | CircuitBuilder.RX(q, angle) -> Some(IonQBackend.SingleQubitRotation("rx", q, angle))
            | CircuitBuilder.RY(q, angle) -> Some(IonQBackend.SingleQubitRotation("ry", q, angle))
            | CircuitBuilder.RZ(q, angle) -> Some(IonQBackend.SingleQubitRotation("rz", q, angle))

            // Two-qubit gates
            | CircuitBuilder.CNOT(c, t) -> Some(IonQBackend.TwoQubit("cnot", c, t))
            | CircuitBuilder.CZ(c, t) -> Some(IonQBackend.TwoQubit("cz", c, t))
            | CircuitBuilder.SWAP(q1, q2) -> Some(IonQBackend.TwoQubit("swap", q1, q2))

            | _ -> None // Unsupported gate

        /// IonQ instructions for one gate: its native form, U3 as RZ(λ)·RY(θ)·RZ(φ) (equal up to
        /// global phase), a barrier as nothing. None for a gate IonQ cannot run;
        /// GateTranspiler.transpileForBackendFully removes the other kinds before conversion.
        let private circuitBuilderGateToIonQGates (gate: CircuitBuilder.Gate) : IonQBackend.IonQGate list option =
            match gate with
            | CircuitBuilder.U3(q, theta, phi, lambda) ->
                Some
                    [
                        IonQBackend.SingleQubitRotation("rz", q, lambda)
                        IonQBackend.SingleQubitRotation("ry", q, theta)
                        IonQBackend.SingleQubitRotation("rz", q, phi)
                    ]
            | CircuitBuilder.Barrier _ -> Some []
            | other -> circuitBuilderGateToIonQGate other |> Option.map List.singleton

        /// Convert CircuitBuilder.Gate to Quil instruction
        let private circuitBuilderGateToQuilGate (gate: CircuitBuilder.Gate) : RigettiBackend.QuilGate option =
            match gate with
            // Single-qubit gates
            | CircuitBuilder.H q -> Some(RigettiBackend.SingleQubit("H", q))
            | CircuitBuilder.X q -> Some(RigettiBackend.SingleQubit("X", q))
            | CircuitBuilder.Y q -> Some(RigettiBackend.SingleQubit("Y", q))
            | CircuitBuilder.Z q -> Some(RigettiBackend.SingleQubit("Z", q))
            | CircuitBuilder.S q -> Some(RigettiBackend.SingleQubit("S", q))
            | CircuitBuilder.T q -> Some(RigettiBackend.SingleQubit("T", q))

            // Rotation gates
            | CircuitBuilder.RX(q, angle) -> Some(RigettiBackend.SingleQubitRotation("RX", angle, q))
            | CircuitBuilder.RY(q, angle) -> Some(RigettiBackend.SingleQubitRotation("RY", angle, q))
            | CircuitBuilder.RZ(q, angle) -> Some(RigettiBackend.SingleQubitRotation("RZ", angle, q))

            // Two-qubit gates (CZ is native for Rigetti)
            | CircuitBuilder.CZ(c, t) -> Some(RigettiBackend.TwoQubit("CZ", c, t))
            | CircuitBuilder.CNOT(c, t) ->
                // CNOT can be decomposed to H-CZ-H on target, but for simplicity
                // Rigetti also supports CNOT directly
                Some(RigettiBackend.TwoQubit("CNOT", c, t))
            | CircuitBuilder.SWAP(q1, q2) -> Some(RigettiBackend.TwoQubit("SWAP", q1, q2))

            // Readout: qubit q into ro[q] (the program declares ro BIT[qubit count])
            | CircuitBuilder.Measure q -> Some(RigettiBackend.Measure(q, $"ro[%d{q}]"))

            // Active reset, for circuits that reuse a qubit after measuring it
            | CircuitBuilder.Reset q -> Some(RigettiBackend.Reset q)

            | _ -> None // Unsupported gate

        /// Quil instructions for one gate: its native form, U3 as RZ(λ)·RY(θ)·RZ(φ) (equal up to
        /// global phase), a barrier as nothing. None for a gate Quil cannot express here;
        /// GateTranspiler.transpileForBackendFully removes the other kinds before conversion.
        let private circuitBuilderGateToQuilGates (gate: CircuitBuilder.Gate) : RigettiBackend.QuilGate list option =
            match gate with
            | CircuitBuilder.U3(q, theta, phi, lambda) ->
                Some
                    [
                        RigettiBackend.SingleQubitRotation("RZ", lambda, q)
                        RigettiBackend.SingleQubitRotation("RY", theta, q)
                        RigettiBackend.SingleQubitRotation("RZ", phi, q)
                    ]
            | CircuitBuilder.Barrier _ -> Some []
            | other -> circuitBuilderGateToQuilGate other |> Option.map List.singleton

        // ========================================================================
        // HELPER: Extract underlying circuit from wrapper
        // ========================================================================

        /// Try to extract CircuitBuilder.Circuit from ICircuit wrapper
        let tryGetCircuit (circuit: ICircuit) : CircuitBuilder.Circuit option =
            match circuit with
            | :? CircuitWrapper as wrapper -> Some wrapper.Circuit
            | :? QaoaCircuitWrapper as wrapper -> Some(qaoaCircuitToCircuit wrapper.QaoaCircuit)
            | _ -> None

        // ========================================================================
        // CONVERSION: ICircuit → Backend-specific formats
        // ========================================================================

        /// Convert ICircuit to IonQCircuit
        ///
        /// Extracts the underlying CircuitBuilder.Circuit and converts gates to IonQ format.
        let toIonQCircuit (circuit: ICircuit) : Result<IonQBackend.IonQCircuit, QuantumError> =
            match tryGetCircuit circuit with
            | None ->
                Error(
                    QuantumError.OperationError(
                        "Circuit extraction",
                        "Cannot extract CircuitBuilder.Circuit from ICircuit wrapper"
                    )
                )
            | Some builderCircuit ->
                // Convert all gates
                let converted =
                    builderCircuit.Gates |> List.rev |> List.map circuitBuilderGateToIonQGates

                // Check if any gates failed to convert
                let unsupportedCount = converted |> List.filter Option.isNone |> List.length

                if unsupportedCount > 0 then
                    Error(
                        QuantumError.OperationError(
                            "Circuit conversion",
                            $"Failed to convert {unsupportedCount} gates to IonQ format - some gate types are not supported by IonQ backend"
                        )
                    )
                else
                    Ok
                        {
                            IonQBackend.Qubits = builderCircuit.QubitCount
                            IonQBackend.Circuit = converted |> List.collect (Option.defaultValue [])
                        }

        /// Convert ICircuit to QuilProgram
        ///
        /// Extracts the underlying CircuitBuilder.Circuit and converts to Quil instructions.
        /// Automatically adds memory declarations for measurements.
        let toQuilProgram (circuit: ICircuit) : Result<RigettiBackend.QuilProgram, QuantumError> =
            match tryGetCircuit circuit with
            | None ->
                Error(
                    QuantumError.OperationError(
                        "Circuit extraction",
                        "Cannot extract CircuitBuilder.Circuit from ICircuit wrapper"
                    )
                )
            | Some builderCircuit ->
                // Convert all gates to Quil instructions
                let converted =
                    builderCircuit.Gates |> List.rev |> List.map circuitBuilderGateToQuilGates

                let instructions = converted |> List.collect (Option.defaultValue [])

                // Check if any gates failed to convert
                let unsupportedCount = converted |> List.filter Option.isNone |> List.length

                if unsupportedCount > 0 then
                    Error(
                        QuantumError.OperationError(
                            "Circuit conversion",
                            $"Failed to convert {unsupportedCount} gates to Quil format - some gate types are not supported by Rigetti backend"
                        )
                    )
                else
                    // Add memory declaration for measurement results
                    // Rigetti requires: DECLARE ro BIT[numQubits]
                    let memoryDeclaration =
                        RigettiBackend.DeclareMemory("ro", "BIT", builderCircuit.QubitCount)

                    Ok
                        {
                            RigettiBackend.Declarations = [ memoryDeclaration ]
                            RigettiBackend.Instructions = instructions
                        }

        /// Try to extract QaoaCircuit from ICircuit wrapper
        let tryGetQaoaCircuit (circuit: ICircuit) : QaoaCircuit option =
            match circuit with
            | :? QaoaCircuitWrapper as wrapper -> Some wrapper.QaoaCircuit
            | :? CircuitWrapper as wrapper ->
                (circuitToQaoaCircuit wrapper.Circuit)
                |> Result.map (fun qaoa -> Some qaoa)
                |> Result.defaultValue None
            | _ -> None

    // ============================================================================
    // CONVENIENCE FUNCTIONS - Wrap circuits in ICircuit interface
    // ============================================================================

    /// Wrap a CircuitBuilder.Circuit to implement ICircuit
    let wrapCircuit (circuit: CircuitBuilder.Circuit) : ICircuit = CircuitWrapper(circuit) :> ICircuit

    /// Wrap a QaoaCircuit to implement ICircuit
    let wrapQaoaCircuit (circuit: QaoaCircuit) : ICircuit = QaoaCircuitWrapper(circuit) :> ICircuit
