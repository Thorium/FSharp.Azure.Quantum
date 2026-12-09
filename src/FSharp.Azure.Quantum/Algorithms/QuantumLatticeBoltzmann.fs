namespace FSharp.Azure.Quantum.Algorithms

open System
open System.Threading
open System.Threading.Tasks
open FSharp.Azure.Quantum
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Core.BackendAbstraction
open FSharp.Azure.Quantum.Core.CircuitAbstraction
open FSharp.Azure.Quantum.CircuitBuilder

/// Quantum lattice Boltzmann method (QLBM) for linear advection–diffusion of a scalar
/// (heat, a pollutant, a dye) carried by a uniform velocity, in 1, 2 or 3 dimensions.
///
/// Encoding: the distribution functions f_i(x) are the amplitudes of one state over a
/// position register (log2 cells qubits per axis) and a velocity register (⌈log2 q⌉ qubits).
/// Every gate comes from the lattice structure, never from a dense matrix:
/// - streaming is a modular increment or decrement of an axis register, controlled by the
///   velocity register: O(q·d·log N) multi-controlled X gates;
/// - BGK collision f* = (1 − ω)f + ω·a·ρ, with a the equilibrium populations of unit density
///   (`equilibrium`), is the rank-one-plus-identity operator (1 − ω)I + ω·|a⟩⟨1|, block-encoded
///   as a linear combination of unitaries with two ancillas per collision (one at ω = 1), success when all read 0. With ancilla
///   reuse the same ancillas serve every collision: a log2 failure counter is incremented by
///   them and they are reset, so the width grows with log(steps);
/// - the initial state is the equilibrium of the initial concentration: a product of
///   |a⟩ on the velocity register and the concentration on the position register.
///
/// Readout: before measuring, the velocity register is mapped so that its |0⟩ amplitude is
/// ρ(x)/√q. Post-selected counts n(x) give ρ(x) ∝ √n(x), scaled by the conserved mass.
/// Every result comes from measured shots (recorded counts on cloud hardware).
///
/// Walls: a no-flux axis is simulated as a periodic axis of twice the length holding the
/// mirrored field (one extra qubit), which is exact for zero velocity along that axis.
///
/// Accuracy: the equilibrium carries the flow's u² in its second moment, so drift is u and the
/// diffusivity along every axis is `diffusivity` for any flow speed. A flow oblique to the axes
/// adds a cross-axis term −(1/ω − 1/2)·u_a·u_b that these axis-aligned lattices cannot cancel.
///
/// Limits: positivity of the populations needs ω ≤ 1 and a flow slow enough that no
/// equilibrium population is negative. The success probability is ‖ρ(T)‖²/(q‖f(0)‖²·Πα²),
/// where α is the collision normalisation: α = 1 for D1Q2, D2Q4 and D3Q6 at rest and close to 1 for slow flow, so on
/// those lattices the success probability falls only as the field spreads out.
module QuantumLatticeBoltzmann =

    // ========================================================================
    // LATTICES
    // ========================================================================

    /// Velocity set DdQq: d dimensions, q discrete velocities. D1Q2, D2Q4 and D3Q6 have no rest
    /// population and equal weights, which makes the collision cheapest to block-encode.
    type Lattice =
        | D1Q2
        | D1Q3
        | D2Q4
        | D2Q5
        | D3Q6
        | D3Q7

    /// Velocities c_i (one integer per axis), weights w_i (the equilibrium populations of a fluid
    /// at rest) and squared lattice sound speed c_s².
    type LatticeModel =
        {
            Lattice: Lattice
            Dimensions: int
            Velocities: int[][]
            Weights: float[]
            SoundSpeedSquared: float
        }

    let latticeModel (lattice: Lattice) : LatticeModel =
        let axisPairs dims =
            [|
                for d in 0 .. dims - 1 do
                    yield Array.init dims (fun k -> if k = d then 1 else 0)
                    yield Array.init dims (fun k -> if k = d then -1 else 0)
            |]

        let model dims rest restWeight movingWeight cs2 =
            let moving = axisPairs dims

            let velocities =
                if rest then
                    Array.append [| Array.zeroCreate dims |] moving
                else
                    moving

            let weights =
                if rest then
                    Array.append [| restWeight |] (Array.create moving.Length movingWeight)
                else
                    Array.create moving.Length movingWeight

            {
                Lattice = lattice
                Dimensions = dims
                Velocities = velocities
                Weights = weights
                SoundSpeedSquared = cs2
            }

        match lattice with
        | D1Q2 -> model 1 false 0.0 (1.0 / 2.0) 1.0
        | D1Q3 -> model 1 true (2.0 / 3.0) (1.0 / 6.0) (1.0 / 3.0)
        | D2Q4 -> model 2 false 0.0 (1.0 / 4.0) (1.0 / 2.0)
        | D2Q5 -> model 2 true (1.0 / 3.0) (1.0 / 6.0) (1.0 / 3.0)
        | D3Q6 -> model 3 false 0.0 (1.0 / 6.0) (1.0 / 3.0)
        | D3Q7 -> model 3 true (1.0 / 4.0) (1.0 / 8.0) (1.0 / 4.0)

    let private hasRestPopulation (model: LatticeModel) =
        model.Velocities |> Array.exists (Array.forall ((=) 0))

    /// The lattice without a rest population for `dimensions` (1, 2 or 3).
    let defaultLattice (dimensions: int) : Lattice voption =
        match dimensions with
        | 1 -> ValueSome D1Q2
        | 2 -> ValueSome D2Q4
        | 3 -> ValueSome D3Q6
        | _ -> ValueNone

    // ========================================================================
    // PROBLEM (lattice units: cell size 1, time step 1)
    // ========================================================================

    /// Behaviour at the two ends of an axis.
    type Boundary =
        /// The axis wraps around.
        | Periodic
        /// Walls that nothing crosses. Needs zero velocity along the axis.
        | NoFlux

    /// Initial concentration on the grid (non-negative, not all zero).
    type InitialField =
        /// All mass in one cell (one coordinate per axis). Prepared with O(log N) gates.
        | PointSource of cell: int[]
        /// A product of one profile per axis (each of that axis's cell count). Prepared axis by
        /// axis: O(N) gates per axis for a general profile, O(log N) for a one- or two-cell one.
        | Profiles of profiles: float[][]
        /// Any field, cell index x₀ + N₀·(x₁ + N₁·x₂). Prepared with O(cells) gates.
        | Field of values: float[]

    type Problem =
        {
            Lattice: Lattice
            /// log2 of the cell count along each axis.
            AxisQubits: int[]
            Boundaries: Boundary[]
            /// BGK relaxation rate ω = 1/τ, in (0, 1].
            Relaxation: float
            /// Uniform velocity, cells per step, one value per axis.
            Velocity: float[]
            /// Time steps (streaming steps) to run.
            Steps: int
            Initial: InitialField
            /// Reuse one set of collision ancillas: after each collision a failure counter of
            /// ⌈log2(failures + 1)⌉ qubits is incremented by the ancillas, which are then reset
            /// (mid-circuit measurement). Width grows with log(steps) instead of steps. Needs a
            /// backend that runs reset: Rigetti (Quil RESET), Quantinuum, Atom Computing and IQM
            /// (OpenQASM reset), or a
            /// simulator, which runs it trajectory by trajectory.
            AncillaReuse: bool
        }

    /// Variance each axis gains per step at ω = 1, once the flow's drift is taken out: c_s² on a
    /// lattice with a rest population, c_s²(1 − |u|²) on one without (every population moves, so
    /// the flow's own u² comes out of what is left to diffuse). `velocity` in cells per step.
    let diffusionSpeedSquared (lattice: Lattice) (velocity: float[]) : float =
        let model = latticeModel lattice
        let speedSquared = velocity |> Array.sumBy (fun u -> u * u)

        if hasRestPopulation model then
            model.SoundSpeedSquared
        else
            model.SoundSpeedSquared * (1.0 - speedSquared)

    /// Smallest diffusivity in lattice units (D·Δt/Δx²) that ω ≤ 1 allows for a flow of cell
    /// Péclet number `peclet` = |u|·Δx/D: κ/2, solved together with κ's own dependence on the
    /// flow on a lattice without a rest population.
    let minDiffusivity (lattice: Lattice) (peclet: float) : float =
        let model = latticeModel lattice
        let cs2 = model.SoundSpeedSquared

        if hasRestPopulation model then
            cs2 / 2.0
        else
            cs2 / (1.0 + sqrt (1.0 + cs2 * cs2 * peclet * peclet))

    /// Equilibrium populations a_i of unit density for a flow of `velocity` cells per step:
    /// (κ + u_d² ± u_d)/2 for the two populations moving along axis d, with κ =
    /// `diffusionSpeedSquared`, and the remainder at rest. They sum to 1, drift at u, and spread
    /// each axis by κ per step, so the diffusivity along an axis does not depend on the flow.
    let equilibrium (lattice: Lattice) (velocity: float[]) : float[] =
        let model = latticeModel lattice
        let kappa = diffusionSpeedSquared lattice velocity
        let speedSquared = velocity |> Array.sumBy (fun u -> u * u)

        model.Velocities
        |> Array.map (fun c ->
            match Array.tryFindIndex (fun cd -> cd <> 0) c with
            | None -> 1.0 - float model.Dimensions * kappa - speedSquared
            | Some d -> (kappa + velocity[d] * velocity[d] + float c[d] * velocity[d]) / 2.0)

    /// Whether no equilibrium population is negative at `velocity` (cells per step). Rounding can
    /// leave a population that is exactly zero (a flow near one cell per step) slightly
    /// negative: within 1e-12 it counts as zero.
    let isRealisable (lattice: Lattice) (velocity: float[]) : bool =
        equilibrium lattice velocity |> Array.forall (fun a -> a >= -1e-12)

    /// Diffusivity of `problem` along each axis, in lattice units: κ(1/ω − 1/2), with κ =
    /// `diffusionSpeedSquared`.
    let diffusivity (problem: Problem) : float =
        diffusionSpeedSquared problem.Lattice problem.Velocity * (1.0 / problem.Relaxation - 0.5)

    // ========================================================================
    // DERIVED LAYOUT
    // ========================================================================

    /// Qubit layout and constants of a validated problem.
    type private Layout =
        {
            Model: LatticeModel
            /// Cells per axis of the problem.
            Shape: int[]
            /// Cells per axis as simulated (doubled on no-flux axes).
            SimulatedShape: int[]
            /// First qubit of each axis register.
            AxisOffsets: int[]
            /// Qubits of each simulated axis register.
            SimulatedAxisQubits: int[]
            VelocityQubits: int[]
            /// Collisions run (steps − 1: the first step starts at equilibrium).
            Collisions: int
            /// Ancillas per collision: [| select; flag |], or [| flag |] at ω = 1.
            PerCollision: int
            FirstAncilla: int
            /// Failure counter, little-endian; empty without ancilla reuse.
            Counter: int[]
            TotalQubits: int
            /// Equilibrium direction amplitudes a_i (padded with zeros to 2^m).
            EquilibriumDirections: float[]
            /// Uniform over the q real directions (padded with zeros to 2^m).
            UniformDirections: float[]
            /// Collision normalisation α = (1 − ω) + ω‖a‖√q.
            Normalisation: float
            /// RY angle of each collision's select ancilla.
            SelectAngle: float
            Mass: float
        }

    /// Ancillas of collision `s` (0-based); with ancilla reuse every collision has the same ones.
    let private ancillasOf (layout: Layout) (s: int) : int[] =
        let offset = if layout.Counter.Length > 0 then 0 else layout.PerCollision * s
        Array.init layout.PerCollision (fun k -> layout.FirstAncilla + offset + k)

    /// Every distinct ancilla qubit.
    let private ancillaQubits (layout: Layout) : int[] =
        let count =
            if layout.Counter.Length > 0 then
                layout.PerCollision
            else
                layout.PerCollision * layout.Collisions

        Array.init count (fun k -> layout.FirstAncilla + k)

    /// Bits needed to count 0 … n.
    let private bitsFor (n: int64) =
        let rec go bits = if (1L <<< bits) > n then bits else go (bits + 1)
        go 0

    /// Most time steps: fresh ancillas take two qubits per step, and qubit indices are 32-bit.
    [<Literal>]
    let MaxSteps = 1 <<< 29

    /// Most cells an initial profile (per axis) or field (in all) may hold: either is prepared
    /// with O(cells) rotations, and 2^20 of them is already a million-gate preparation.
    [<Literal>]
    let MaxDenseCells = 1048576

    /// Profile along one simulated axis: the problem's profile, mirrored on a no-flux axis.
    let private simulatedProfile (boundary: Boundary) (profile: float[]) =
        match boundary with
        | Periodic -> profile
        | NoFlux -> Array.append profile (Array.rev profile)

    let private initialMass (initial: InitialField) =
        match initial with
        | PointSource _ -> 1.0
        | Profiles profiles -> profiles |> Array.fold (fun acc p -> acc * Array.sum p) 1.0
        | Field values -> Array.sum values

    let private validationError field reason =
        Error(QuantumError.ValidationError(field, reason))

    let private validateInitial (shape: int[]) (simulatedCells: int64) (initial: InitialField) : Result<unit, QuantumError> =
        let usable (values: float[]) =
            values |> Array.forall (fun v -> Double.IsFinite v && v >= 0.0)
            && values |> Array.exists (fun v -> v > 0.0)

        match initial with
        | PointSource cell ->
            if cell.Length <> shape.Length then
                validationError "Initial" $"a point source needs {shape.Length} coordinates, got {cell.Length}"
            elif Array.exists2 (fun c n -> c < 0 || c >= n) cell shape then
                validationError "Initial" $"point source %A{cell} lies outside the grid %A{shape}"
            else
                Ok()
        | Profiles profiles ->
            if profiles.Length <> shape.Length then
                validationError "Initial" $"needs one profile per axis ({shape.Length}), got {profiles.Length}"
            elif Array.exists2 (fun (p: float[]) n -> p.Length <> n) profiles shape then
                validationError "Initial" $"profile lengths must equal the cells per axis %A{shape}"
            elif shape |> Array.exists (fun n -> n > MaxDenseCells) then
                validationError
                    "Initial"
                    $"a profile takes O(cells) gates, so at most {MaxDenseCells} cells per axis; a point source takes O(log cells)"
            elif not (Array.forall usable profiles) then
                validationError "Initial" "every profile must be finite, non-negative and not all zero"
            else
                Ok()
        | Field values ->
            let cells = shape |> Array.fold (fun acc n -> acc * int64 n) 1L

            if int64 values.Length <> cells then
                validationError "Initial" $"the field has {values.Length} values, the grid {cells} cells"
            elif simulatedCells > int64 MaxDenseCells then
                validationError
                    "Initial"
                    $"a field takes O(cells) gates, so at most {MaxDenseCells} cells as simulated (no-flux axes double), got {simulatedCells}"
            elif not (usable values) then
                validationError "Initial" "the field must be finite, non-negative and not all zero"
            else
                Ok()

    let private layoutOf (problem: Problem) : Result<Layout, QuantumError> =
        let model = latticeModel problem.Lattice
        let dims = model.Dimensions

        if problem.AxisQubits.Length <> dims then
            validationError "AxisQubits" $"{problem.Lattice} needs {dims} axes, got {problem.AxisQubits.Length}"
        elif problem.Boundaries.Length <> dims then
            validationError "Boundaries" $"needs one boundary per axis ({dims}), got {problem.Boundaries.Length}"
        elif problem.Velocity.Length <> dims then
            validationError "Velocity" $"needs one component per axis ({dims}), got {problem.Velocity.Length}"
        elif problem.AxisQubits |> Array.exists (fun n -> n < 1 || n > 30) then
            validationError "AxisQubits" "each axis needs 1 to 30 qubits (2 to 2^30 cells)"
        elif Array.exists2 (fun n b -> b = NoFlux && n > 29) problem.AxisQubits problem.Boundaries then
            validationError "AxisQubits" "a no-flux axis is simulated mirrored at twice its length, so at most 29 qubits"
        elif not (problem.Relaxation > 0.0 && problem.Relaxation <= 1.0) then
            validationError
                "Relaxation"
                $"ω must lie in (0, 1] so populations stay non-negative, got {problem.Relaxation}"
        elif problem.Steps < 1 || problem.Steps > MaxSteps then
            validationError "Steps" $"1 to {MaxSteps} time steps, got {problem.Steps}"
        elif problem.Velocity |> Array.exists (fun u -> not (Double.IsFinite u)) then
            validationError "Velocity" "components must be finite"
        elif
            Array.exists2 (fun b u -> b = NoFlux && u <> 0.0) problem.Boundaries problem.Velocity
        then
            validationError "Boundaries" "a no-flux axis needs zero velocity along it"
        else
            if not (isRealisable problem.Lattice problem.Velocity) then
                validationError
                    "Velocity"
                    $"%A{problem.Velocity} cells per step is too fast for {problem.Lattice}: an equilibrium population would be negative"
            else
                let a = equilibrium problem.Lattice problem.Velocity |> Array.map (max 0.0)
                let shape = problem.AxisQubits |> Array.map (fun n -> 1 <<< n)

                let simAxisQubits =
                    Array.map2
                        (fun n b ->
                            match b with
                            | Periodic -> n
                            | NoFlux -> n + 1)
                        problem.AxisQubits
                        problem.Boundaries

                let positionQubits = Array.sum simAxisQubits

                if positionQubits > 62 then
                    validationError
                        "AxisQubits"
                        $"{positionQubits} position qubits; cell indices are 64-bit, so at most 62"
                else
                    match validateInitial shape (1L <<< positionQubits) problem.Initial with
                    | Error e -> Error e
                    | Ok() ->
                        let offsets = Array.scan (+) 0 simAxisQubits |> Array.take dims
                        let q = model.Velocities.Length
                        let m = bitsFor (int64 (q - 1))
                        let collisions = problem.Steps - 1
                        // At ω = 1 the identity term vanishes and the flag alone encodes C.
                        let perCollision = if problem.Relaxation = 1.0 then 1 else 2
                        let first = positionQubits + m
                        let reuse = problem.AncillaReuse && collisions > 0

                        // Each ancilla that reads 1 adds one, so the counter must hold
                        // perCollision × collisions without wrapping back to 0.
                        let counter =
                            if reuse then
                                Array.init (bitsFor (int64 perCollision * int64 collisions)) (fun k ->
                                    first + perCollision + k)
                            else
                                [||]

                        let ancillaCount = if reuse then perCollision else perCollision * collisions

                        let padded (values: float[]) =
                            Array.init (1 <<< m) (fun i -> if i < values.Length then values[i] else 0.0)

                        let aNorm = a |> Array.sumBy (fun x -> x * x) |> sqrt
                        let omega = problem.Relaxation
                        let alpha = (1.0 - omega) + omega * aNorm * sqrt (float q)

                        Ok
                            {
                                Model = model
                                Shape = shape
                                SimulatedShape = simAxisQubits |> Array.map (fun n -> 1 <<< n)
                                AxisOffsets = offsets
                                SimulatedAxisQubits = simAxisQubits
                                VelocityQubits = Array.init m (fun k -> positionQubits + k)
                                Collisions = collisions
                                PerCollision = perCollision
                                FirstAncilla = first
                                Counter = counter
                                TotalQubits = first + ancillaCount + counter.Length
                                EquilibriumDirections = padded a
                                UniformDirections = padded (Array.create q (1.0 / sqrt (float q)))
                                Normalisation = alpha
                                SelectAngle = 2.0 * acos (sqrt (max 0.0 (1.0 - omega) / alpha))
                                Mass = initialMass problem.Initial
                            }

    // ========================================================================
    // GATE BUILDING BLOCKS
    // ========================================================================

    /// X on `target` when every control is |1⟩.
    let private mcx (controls: int list) (target: int) : Gate list =
        match controls with
        | [] -> [ X target ]
        | [ c ] -> [ CNOT(c, target) ]
        | [ c1; c2 ] -> [ CCX(c1, c2, target) ]
        | _ -> [ H target; MCZ(controls, target); H target ]

    /// RY(θ) on `target` when every control is |1⟩.
    let private mcry (controls: int list) (target: int) (theta: float) : Gate list =
        if abs theta < 1e-15 then
            []
        else
            match controls with
            | [] -> [ RY(target, theta) ]
            | [ c ] -> [ CRY(c, target, theta) ]
            | _ ->
                let flip = mcx controls target
                [ RY(target, theta / 2.0) ] @ flip @ [ RY(target, -theta / 2.0) ] @ flip

    /// `inner` applied when `qubits` hold `pattern` (bit k of pattern on qubits[k]): X on the
    /// qubits whose pattern bit is 0, before and after.
    let private onPattern (qubits: int[]) (pattern: int) (inner: Gate list) : Gate list =
        let flips =
            qubits
            |> Array.indexed
            |> Array.choose (fun (k, q) -> if (pattern >>> k) &&& 1 = 0 then Some(X q) else None)
            |> List.ofArray

        flips @ inner @ flips

    /// Inverse of a gate list made of self-inverse gates and RY/CRY rotations.
    let private inverse (gates: Gate list) : Gate list =
        gates
        |> List.rev
        |> List.map (function
            | RY(q, t) -> RY(q, -t)
            | CRY(c, q, t) -> CRY(c, q, -t)
            | g -> g)

    /// Prepares Σ_i v_i|i⟩ (v non-negative, length 2^k, bit j of i on qubits[j]) from |0…0⟩
    /// with a binary tree of RY rotations, each also controlled by `controls`. For the small
    /// velocity register only: O(2^k) multi-controlled rotations.
    let private treePreparation (controls: int list) (qubits: int[]) (values: float[]) : Gate list =
        let k = qubits.Length

        [
            for level in k - 1 .. -1 .. 0 do
                let higherQubits = qubits[level + 1 .. k - 1]

                for prefix in 0 .. (1 <<< (k - 1 - level)) - 1 do
                    let mass bit =
                        let mutable sum = 0.0

                        for low in 0 .. (1 <<< level) - 1 do
                            let v = values[(prefix <<< (level + 1)) ||| (bit <<< level) ||| low]
                            sum <- sum + v * v

                        sum

                    let m0, m1 = mass 0, mass 1

                    if m1 > 0.0 then
                        let theta = 2.0 * atan2 (sqrt m1) (sqrt m0)

                        yield!
                            onPattern
                                higherQubits
                                prefix
                                (mcry (controls @ List.ofArray higherQubits) qubits[level] theta)
        ]

    /// Prepares |x0⟩, or (|x0⟩ + |x1⟩)/√2 for two cells (a mirrored point source), on an axis
    /// register from |0…0⟩ with O(log N) gates: X gates, then H and CNOTs.
    let private sparsePreparation (qubits: int[]) (cells: int list) : Gate list =
        let basis (index: int) =
            qubits
            |> Array.indexed
            |> Array.choose (fun (k, q) -> if (index >>> k) &&& 1 = 1 then Some(X q) else None)
            |> List.ofArray

        match cells with
        | [ x0 ] -> basis x0
        | [ x0; x1 ] ->
            let diff = x0 ^^^ x1
            let j = Seq.find (fun k -> (diff >>> k) &&& 1 = 1) (seq { 0 .. qubits.Length - 1 })
            // Every bit but j as in x0; bit j in superposition; the term whose bit j matches
            // x1 then gets x1's other differing bits.
            let setOthers = basis (x0 &&& ~~~(1 <<< j))
            let x1BitJ = (x1 >>> j) &&& 1

            let fanOut =
                [
                    for k in 0 .. qubits.Length - 1 do
                        if k <> j && (diff >>> k) &&& 1 = 1 then
                            yield CNOT(qubits[j], qubits[k])
                ]

            let controlled =
                if x1BitJ = 1 then
                    fanOut
                else
                    [ X qubits[j] ] @ fanOut @ [ X qubits[j] ]

            setOthers @ [ H qubits[j] ] @ controlled
        | _ -> invalidArg (nameof cells) "one or two cells"

    /// Prepares a non-negative profile (length 2^n) on an axis register from |0…0⟩: sparse gates
    /// for one cell or two equal cells, Möttönen state preparation otherwise.
    let private profilePreparation (totalQubits: int) (qubits: int[]) (profile: float[]) : Gate list =
        let nonZero = profile |> Array.indexed |> Array.filter (fun (_, v) -> v > 0.0)

        match nonZero with
        | [| (x0, _) |] -> sparsePreparation qubits [ x0 ]
        | [| (x0, v0); (x1, v1) |] when abs (v0 - v1) <= 1e-12 * max v0 v1 -> sparsePreparation qubits [ x0; x1 ]
        | _ ->
            empty totalQubits
            |> MottonenStatePreparation.prepareStateFromRealAmplitudes profile qubits
            |> getGates

    /// Modular increment (+1) or decrement (−1) of an axis register, controlled by `controls`.
    let private shift (controls: int list) (register: int[]) (direction: int) : Gate list =
        let increment =
            [
                for k in register.Length - 1 .. -1 .. 0 do
                    yield! mcx (controls @ List.ofArray register[0 .. k - 1]) register[k]
            ]

        if direction > 0 then increment else List.rev increment

    // ========================================================================
    // CIRCUIT
    // ========================================================================

    let private axisRegister (layout: Layout) (d: int) =
        Array.init layout.SimulatedAxisQubits[d] (fun k -> layout.AxisOffsets[d] + k)

    /// Original coordinate of a simulated coordinate on a mirrored (no-flux) axis.
    let private unmirror (shapeD: int) (simulatedD: int) (x: int) =
        if simulatedD = shapeD || x < shapeD then
            x
        else
            simulatedD - 1 - x

    let private initialPreparation (problem: Problem) (layout: Layout) : Gate list =
        let dims = layout.Model.Dimensions

        let perAxis (profiles: float[][]) =
            [
                for d in 0 .. dims - 1 do
                    yield!
                        profilePreparation
                            layout.TotalQubits
                            (axisRegister layout d)
                            (simulatedProfile problem.Boundaries[d] profiles[d])
            ]

        let positions =
            match problem.Initial with
            | PointSource cell ->
                // Never a dense profile: an axis may hold 2^30 cells.
                [
                    for d in 0 .. dims - 1 do
                        let cells =
                            match problem.Boundaries[d] with
                            | Periodic -> [ cell[d] ]
                            | NoFlux -> [ cell[d]; layout.SimulatedShape[d] - 1 - cell[d] ]

                        yield! sparsePreparation (axisRegister layout d) cells
                ]
            | Profiles profiles -> perAxis profiles
            | Field values ->
                let simCells = layout.SimulatedShape |> Array.fold (( * )) 1

                let extended =
                    Array.init simCells (fun index ->
                        let mutable rest = index
                        let mutable original = 0
                        let mutable stride = 1

                        for d in 0 .. dims - 1 do
                            let x = rest % layout.SimulatedShape[d]
                            rest <- rest / layout.SimulatedShape[d]
                            original <- original + stride * unmirror layout.Shape[d] layout.SimulatedShape[d] x
                            stride <- stride * layout.Shape[d]

                        values[original])

                let allPosition =
                    Array.init (Array.sum layout.SimulatedAxisQubits) id

                profilePreparation layout.TotalQubits allPosition extended

        positions @ treePreparation [] layout.VelocityQubits layout.EquilibriumDirections

    let private streaming (layout: Layout) : Gate list =
        [
            for i in 0 .. layout.Model.Velocities.Length - 1 do
                let c = layout.Model.Velocities[i]

                for d in 0 .. layout.Model.Dimensions - 1 do
                    if c[d] <> 0 then
                        yield!
                            onPattern
                                layout.VelocityQubits
                                i
                                (shift (List.ofArray layout.VelocityQubits) (axisRegister layout d) c[d])
        ]

    /// Block encoding of C/α on the velocity register, success when every ancilla reads 0.
    /// With (select, flag): (1 − ω)I + ω|a⟩⟨1| as a two-term LCU whose second term projects
    /// through the flag. With the flag alone (ω = 1): |a⟩⟨1| = ‖a‖√q·U_a|0⟩⟨0|U_s†.
    let private collision (layout: Layout) (ancillas: int[]) : Gate list =
        let vel = layout.VelocityQubits

        match ancillas with
        | [| flag |] ->
            inverse (treePreparation [] vel layout.UniformDirections)
            @ [ X flag ]
            @ onPattern vel 0 (mcx (List.ofArray vel) flag)
            @ treePreparation [] vel layout.EquilibriumDirections
        | _ ->
            let select, flag = ancillas[0], ancillas[1]

            [ RY(select, layout.SelectAngle); CNOT(select, flag) ]
            @ inverse (treePreparation [ select ] vel layout.UniformDirections)
            @ onPattern vel 0 (mcx (select :: List.ofArray vel) flag)
            @ treePreparation [ select ] vel layout.EquilibriumDirections
            @ [ RY(select, -layout.SelectAngle) ]

    /// Maps the velocity register so that its |0⟩ amplitude is ρ(x)/√q.
    let private densityReadout (layout: Layout) : Gate list =
        inverse (treePreparation [] layout.VelocityQubits layout.UniformDirections)

    /// With ancilla reuse: the counter gains one for each ancilla that reads 1, then the ancillas
    /// are reset. The counter keeps what post-selection needs, so the run passes every
    /// collision exactly when it reads 0 at the end.
    let private countAndReset (layout: Layout) (ancillas: int[]) : Gate list =
        if layout.Counter.Length = 0 then
            []
        else
            [
                for a in ancillas do
                    yield! shift [ a ] layout.Counter 1

                for a in ancillas do
                    yield Reset a
            ]

    let private circuitOf (problem: Problem) (layout: Layout) : Circuit =
        let steps =
            [
                for s in 1 .. problem.Steps do
                    // The state starts at equilibrium, which the first collision leaves unchanged.
                    if s > 1 then
                        let ancillas = ancillasOf layout (s - 2)
                        yield! collision layout ancillas
                        yield! countAndReset layout ancillas

                    yield! streaming layout
            ]

        let gates = initialPreparation problem layout @ steps @ densityReadout layout
        { QubitCount = layout.TotalQubits; Gates = List.rev gates }

    /// The circuit of `problem`: position registers (axis 0 from qubit 0), the velocity register,
    /// then the ancillas of each collision (two, or one at ω = 1), then the failure counter when
    /// ancillas are reused. No measurement gates; Reset gates only with ancilla reuse.
    let circuit (problem: Problem) : QuantumResult<Circuit> =
        layoutOf problem |> Result.map (circuitOf problem)

    // ========================================================================
    // RESOURCES
    // ========================================================================

    type ResourceEstimate =
        {
            Qubits: int
            PositionQubits: int
            VelocityQubits: int
            AncillaQubits: int
            /// Failure-counter qubits (ancilla reuse only).
            CounterQubits: int
            /// Mid-circuit resets (ancilla reuse only).
            Resets: int64
            Collisions: int
            /// Gates as built, before a backend transpiles them.
            Gates: int64
            TwoQubitGates: int64
            /// Toffoli and multi-controlled Z gates.
            MultiControlledGates: int64
            /// Most controls on one gate.
            MaxControls: int
            /// Collision normalisation α ≥ 1.
            CollisionNormalisation: float
            /// Bounds on the post-selection probability of one collision:
            /// (ω²‖a‖² + (1 − ω)²)/α² ≤ p ≤ (‖C‖₂/α)².
            SuccessPerCollision: float * float
        }

    /// Largest singular value of C = (1 − ω)I + ω·a·1ᵀ (q × q), by power iteration on CᵀC.
    let private collisionNorm (omega: float) (a: float[]) =
        let q = a.Length
        let apply (v: float[]) = let rho = Array.sum v in Array.init q (fun i -> (1.0 - omega) * v[i] + omega * a[i] * rho)

        let applyT (v: float[]) =
            let av = Array.fold2 (fun acc ai vi -> acc + ai * vi) 0.0 a v
            Array.init q (fun i -> (1.0 - omega) * v[i] + omega * av)

        let normalise (v: float[]) = let n = v |> Array.sumBy (fun x -> x * x) |> sqrt in v |> Array.map (fun x -> x / n)
        let mutable v = normalise (Array.init q (fun i -> 1.0 + 0.1 * float i))

        for _ in 1..500 do
            v <- normalise (applyT (apply v))

        apply v |> Array.sumBy (fun x -> x * x) |> sqrt

    /// Gate counts of a gate list.
    type private Tally =
        {
            Gates: int64
            TwoQubit: int64
            Multi: int64
            Resets: int64
            MaxControls: int
        }

    let private tally (gates: Gate list) : Tally =
        gates
        |> List.fold
            (fun t gate ->
                let t = { t with Gates = t.Gates + 1L }

                match gate with
                | CNOT _ | CZ _ | CP _ | CRX _ | CRY _ | CRZ _ | SWAP _ | RXX _ | RYY _ | RZZ _ ->
                    { t with
                        TwoQubit = t.TwoQubit + 1L
                        MaxControls = max t.MaxControls 1
                    }
                | CCX _ ->
                    { t with
                        Multi = t.Multi + 1L
                        MaxControls = max t.MaxControls 2
                    }
                | MCZ(controls, _) ->
                    { t with
                        Multi = t.Multi + 1L
                        MaxControls = max t.MaxControls controls.Length
                    }
                | Reset _ -> { t with Resets = t.Resets + 1L }
                | _ -> t)
            {
                Gates = 0L
                TwoQubit = 0L
                Multi = 0L
                Resets = 0L
                MaxControls = 0
            }

    /// `count` copies of `b` added to `a`.
    let private addTimes (count: int64) (b: Tally) (a: Tally) : Tally =
        {
            Gates = a.Gates + count * b.Gates
            TwoQubit = a.TwoQubit + count * b.TwoQubit
            Multi = a.Multi + count * b.Multi
            Resets = a.Resets + count * b.Resets
            MaxControls = if count > 0L then max a.MaxControls b.MaxControls else a.MaxControls
        }

    /// Counts the circuit part by part (every step streams with the same gates, every collision
    /// collides with the same gates), so it never holds the whole gate list.
    let estimate (problem: Problem) : QuantumResult<ResourceEstimate> =
        layoutOf problem
        |> Result.map (fun layout ->
            let firstAncillas = ancillasOf layout 0

            let counts =
                tally (initialPreparation problem layout @ densityReadout layout)
                |> addTimes (int64 problem.Steps) (tally (streaming layout))
                |> addTimes
                    (int64 layout.Collisions)
                    (tally (collision layout firstAncillas @ countAndReset layout firstAncillas))

            let omega = problem.Relaxation
            let a = layout.EquilibriumDirections |> Array.take layout.Model.Velocities.Length
            let aNorm2 = a |> Array.sumBy (fun x -> x * x)
            let alpha = layout.Normalisation
            let lower = (omega * omega * aNorm2 + (1.0 - omega) ** 2.0) / (alpha * alpha)
            let upper = (collisionNorm omega a / alpha) ** 2.0

            {
                Qubits = layout.TotalQubits
                PositionQubits = Array.sum layout.SimulatedAxisQubits
                VelocityQubits = layout.VelocityQubits.Length
                AncillaQubits = (ancillaQubits layout).Length
                CounterQubits = layout.Counter.Length
                Resets = counts.Resets
                Collisions = layout.Collisions
                Gates = counts.Gates
                TwoQubitGates = counts.TwoQubit
                MultiControlledGates = counts.Multi
                MaxControls = counts.MaxControls
                CollisionNormalisation = alpha
                SuccessPerCollision = (min lower upper, min 1.0 upper)
            })

    // ========================================================================
    // FIELD
    // ========================================================================

    /// Concentration over the grid, from measured shots: cells never observed read 0.
    type FlowField =
        {
            /// Cells per axis.
            Shape: int[]
            /// Boundary of each axis (decides how centroids and spreads treat the ends).
            Boundaries: Boundary[]
            /// Concentration of each observed cell, keyed by x₀ + N₀·(x₁ + N₁·x₂).
            Density: Map<int64, float>
            /// Total mass, conserved by the dynamics.
            Mass: float
        }

    let cellIndex (shape: int[]) (cell: int[]) : int64 =
        Array.foldBack2 (fun n x acc -> acc * int64 n + int64 x) shape cell 0L

    let cellOf (shape: int[]) (index: int64) : int[] =
        let mutable rest = index

        Array.init shape.Length (fun d ->
            let x = int (rest % int64 shape[d])
            rest <- rest / int64 shape[d]
            x)

    let densityAt (cell: int[]) (field: FlowField) : float =
        field.Density |> Map.tryFind (cellIndex field.Shape cell) |> Option.defaultValue 0.0

    /// Mass in the box lower ≤ cell < upper (per axis).
    let massIn (lower: int[]) (upper: int[]) (field: FlowField) : float =
        field.Density
        |> Map.fold
            (fun acc index rho ->
                let cell = cellOf field.Shape index

                if Array.forall2 (<=) lower cell && Array.forall2 (<) cell upper then
                    acc + rho
                else
                    acc)
            0.0

    /// Centre of mass along `axis`, in cells. A periodic axis uses the circular mean.
    let centroid (axis: int) (field: FlowField) : float =
        let n = float field.Shape[axis]
        let total = field.Density |> Map.fold (fun acc _ rho -> acc + rho) 0.0

        match field.Boundaries[axis] with
        | NoFlux ->
            (field.Density
             |> Map.fold (fun acc index rho -> acc + rho * float (cellOf field.Shape index).[axis]) 0.0)
            / total
        | Periodic ->
            let s, c =
                field.Density
                |> Map.fold
                    (fun (s, c) index rho ->
                        let angle = 2.0 * Math.PI * float (cellOf field.Shape index).[axis] / n
                        (s + rho * sin angle, c + rho * cos angle))
                    (0.0, 0.0)

            let mean = atan2 s c * n / (2.0 * Math.PI)
            if mean < 0.0 then mean + n else mean

    /// Standard deviation along `axis` about the centroid, in cells. A periodic axis measures
    /// each distance the short way round.
    let spread (axis: int) (field: FlowField) : float =
        let n = float field.Shape[axis]
        let mean = centroid axis field
        let total = field.Density |> Map.fold (fun acc _ rho -> acc + rho) 0.0

        let distance (x: float) =
            let d = x - mean

            match field.Boundaries[axis] with
            | NoFlux -> d
            | Periodic -> d - n * Math.Round(d / n)

        let variance =
            field.Density
            |> Map.fold
                (fun acc index rho ->
                    let d = distance (float (cellOf field.Shape index).[axis])
                    acc + rho * d * d)
                0.0

        sqrt (variance / total)

    /// The field as a dense array (index x₀ + N₀·(x₁ + N₁·x₂)), when it fits one.
    let toArray (field: FlowField) : QuantumResult<float[]> =
        let cells = field.Shape |> Array.fold (fun acc n -> acc * int64 n) 1L

        if cells > int64 Array.MaxLength then
            Error(QuantumError.ValidationError("Shape", $"{cells} cells do not fit one array"))
        else
            let values = Array.zeroCreate (int cells)
            field.Density |> Map.iter (fun index rho -> values[int index] <- rho)
            Ok values

    // ========================================================================
    // CLASSICAL REFERENCE (for validation; never substituted for a quantum run)
    // ========================================================================

    /// The same lattice Boltzmann dynamics computed classically on a dense grid: the reference
    /// a quantum result is checked against. Needs cells × q values in memory.
    let classicalReference (problem: Problem) : QuantumResult<float[]> =
        layoutOf problem
        |> Result.bind (fun layout ->
            let dims = layout.Model.Dimensions
            let q = layout.Model.Velocities.Length
            let simCells = layout.SimulatedShape |> Array.fold (fun acc n -> acc * int64 n) 1L

            if simCells * int64 q > int64 Array.MaxLength then
                Error(QuantumError.ValidationError("AxisQubits", $"{simCells} cells × {q} velocities do not fit memory"))
            else
                let simCells = int simCells
                let a = equilibrium problem.Lattice problem.Velocity |> Array.map (max 0.0)
                let omega = problem.Relaxation

                let simCell (index: int) = cellOf layout.SimulatedShape (int64 index)
                let simIndex (cell: int[]) = int (cellIndex layout.SimulatedShape cell)
                let original (cell: int[]) = Array.init dims (fun d -> unmirror layout.Shape[d] layout.SimulatedShape[d] cell[d])

                let initialAt (cell: int[]) =
                    let o = original cell

                    match problem.Initial with
                    | PointSource source -> if o = source then 1.0 else 0.0
                    | Profiles profiles -> Array.init dims (fun d -> profiles[d].[o[d]]) |> Array.fold (*) 1.0
                    | Field values -> values[int (cellIndex layout.Shape o)]

                let rho0 = Array.init simCells (fun index -> initialAt (simCell index))
                let mutable f = Array.init q (fun i -> rho0 |> Array.map (fun r -> a[i] * r))

                let stream (f: float[][]) =
                    Array.init q (fun i ->
                        let c = layout.Model.Velocities[i]
                        let next = Array.zeroCreate simCells

                        for index in 0 .. simCells - 1 do
                            let cell = simCell index

                            let target =
                                Array.init dims (fun d ->
                                    let n = layout.SimulatedShape[d]
                                    ((cell[d] + c[d]) % n + n) % n)

                            next[simIndex target] <- f[i].[index]

                        next)

                let collide (f: float[][]) =
                    let rho = Array.init simCells (fun x -> f |> Array.sumBy (fun fi -> fi[x]))
                    Array.init q (fun i -> Array.init simCells (fun x -> (1.0 - omega) * f[i].[x] + omega * a[i] * rho[x]))

                for s in 1 .. problem.Steps do
                    if s > 1 then
                        f <- collide f

                    f <- stream f

                let images = 1 <<< (Array.sum layout.SimulatedAxisQubits - Array.sum problem.AxisQubits)
                let cells = layout.Shape |> Array.fold (*) 1
                let density = Array.zeroCreate cells

                for index in 0 .. simCells - 1 do
                    let rho = f |> Array.sumBy (fun fi -> fi[index])
                    let o = int (cellIndex layout.Shape (original (simCell index)))
                    density[o] <- density[o] + rho / float images

                Ok density)

    // ========================================================================
    // EXECUTION
    // ========================================================================

    type QlbmResult =
        {
            Concentration: FlowField
            /// Shots measured (the backend's own shot count on a sampling backend).
            Shots: int
            /// Shots with the velocity register, ancillas and counter all 0. With ancilla reuse on a
            /// simulator the shots come from a run that passed every collision, so only the
            /// velocity readout can reject them.
            KeptShots: int
            /// Estimate of the probability that a shot of the circuit is kept: KeptShots / Shots,
            /// times 1/(Trajectories − 1) for ancilla reuse on a simulator (runs until two pass
            /// every collision: the unbiased estimate of the collision pass probability).
            SuccessProbability: float
            Qubits: int
            Gates: int
            Collisions: int
            BackendName: string
            /// The circuit was submitted as one job (cloud hardware) rather than gate by gate.
            WholeCircuit: bool
            /// State-vector runs (a simulator running ancilla reuse runs until two pass every
            /// collision); 1 otherwise.
            Trajectories: int
        }

    /// Problem checks only: no circuit is built.
    let validate (problem: Problem) : QuantumResult<unit> = layoutOf problem |> Result.map ignore

    /// Qubits the circuit needs; no circuit is built.
    let qubits (problem: Problem) : QuantumResult<int> =
        layoutOf problem |> Result.map (fun layout -> layout.TotalQubits)

    type private Readout =
        {
            Density: Map<int64, float>
            Kept: int
        }

    /// Density from measured shots: ρ_sim(x) ∝ √n(x) over the kept shots, scaled to the
    /// simulated mass, then mirrored images averaged back onto the problem's grid.
    let private readout (layout: Layout) (shots: int[][]) : Readout =
        let dims = layout.Model.Dimensions

        let checkedQubits =
            Array.concat [ layout.VelocityQubits; ancillaQubits layout; layout.Counter ]

        let simulatedCell (bits: int[]) =
            Array.init dims (fun d ->
                Seq.init layout.SimulatedAxisQubits[d] (fun k -> bits[layout.AxisOffsets[d] + k] <<< k)
                |> Seq.fold (|||) 0)

        let counts =
            shots
            |> Array.filter (fun bits -> checkedQubits |> Array.forall (fun q -> bits[q] = 0))
            |> Array.countBy (simulatedCell >> cellIndex layout.SimulatedShape)

        let images =
            Array.fold2 (fun acc s n -> acc * (s / n)) 1 layout.SimulatedShape layout.Shape

        let simulatedMass = layout.Mass * float images
        let rootSum = counts |> Array.sumBy (snd >> float >> sqrt)

        let density =
            counts
            |> Array.fold
                (fun (acc: Map<int64, float>) (simKey, count) ->
                    let simCell = cellOf layout.SimulatedShape simKey
                    let cell = Array.init dims (fun d -> unmirror layout.Shape[d] layout.SimulatedShape[d] simCell[d])
                    let rho = simulatedMass * sqrt (float count) / rootSum / float images

                    acc
                    |> Map.change (cellIndex layout.Shape cell) (function
                        | Some v -> Some(v + rho)
                        | None -> Some rho))
                Map.empty

        {
            Density = density
            Kept = counts |> Array.sumBy snd
        }

    /// State-vector runs of `run` until `needed` of them satisfy `passed`, at most `limit` runs.
    /// Returns the first passing state and the number of runs. A loop, not recursion: a backend
    /// whose tasks complete synchronously would add stack frames with every run.
    let private runUntilPassed
        (run: unit -> Task<QuantumResult<QuantumState>>)
        (passed: QuantumState -> bool)
        (needed: int)
        (limit: int)
        (cancellationToken: CancellationToken)
        : Task<QuantumResult<QuantumState * int>> =
        task {
            let mutable runs = 0
            let mutable passes = 0
            let mutable first = ValueNone
            let mutable failure = ValueNone

            while passes < needed && runs < limit && ValueOption.isNone failure do
                cancellationToken.ThrowIfCancellationRequested()

                match! run () with
                | Error e -> failure <- ValueSome e
                | Ok state ->
                    runs <- runs + 1

                    if passed state then
                        passes <- passes + 1

                        if ValueOption.isNone first then
                            first <- ValueSome state

            return
                match failure, first with
                | ValueSome e, _ -> Error e
                | ValueNone, ValueSome state when passes >= needed -> Ok(state, runs)
                | _ ->
                    Error(
                        QuantumError.OperationError(
                            "QuantumLatticeBoltzmann",
                            $"{passes} of {runs} trajectories passed every collision, {needed} are needed; run more shots or fewer steps"
                        )
                    )
        }

    /// Run `problem` on `backend`: gate by gate where the backend applies gates one at a time
    /// (local simulator), as one whole circuit where it refuses that (cloud hardware). `shots`
    /// is the sample count on a simulator; a sampling backend measures its own shot count.
    /// The circuit must fit the backend's runnable qubits (UnifiedBackend.getRunnableQubits).
    let runAsync
        (problem: Problem)
        (shots: int)
        (backend: IQuantumBackend)
        (cancellationToken: CancellationToken)
        : Task<QuantumResult<QlbmResult>> =
        task {
            if shots < 1 then
                return validationError "Shots" "at least one shot"
            else
                match layoutOf problem with
                | Error e -> return Error e
                | Ok layout ->
                    let problemText =
                        $"Lattice Boltzmann ({problem.Lattice}, %A{layout.Shape} cells, {problem.Steps} steps)"

                    match UnifiedBackend.requireRunnableQubits "Qubits" problemText layout.TotalQubits backend with
                    | Error e -> return Error e
                    | Ok() ->
                        let circuit = circuitOf problem layout
                        let operations = getGates circuit |> List.map QuantumOperation.Gate
                        let reuse = layout.Counter.Length > 0

                        let wholeCircuit () =
                            task {
                                let! state =
                                    backend.ExecuteToStateAsync (CircuitWrapper(circuit) :> ICircuit) cancellationToken

                                return state |> Result.map (fun s -> s, true, 1)
                            }

                        // Asked up front on a one-qubit probe, so a whole-circuit backend is never
                        // asked for an initial 2^n state.
                        let refuses =
                            WholeCircuit.refusesIncremental
                                backend
                                (QuantumState.StateVector(LocalSimulator.StateVector.init 1))

                        let stepped () =
                            match backend.InitializeState layout.TotalQubits with
                            | Error e -> Task.FromResult(Error e)
                            | Ok initial -> UnifiedBackend.applySequenceAsync backend operations initial cancellationToken

                        // A state-vector backend applies each Reset to one sampled trajectory, so
                        // all shots of a run share its mid-circuit outcomes. With ancilla reuse,
                        // runs repeat until two pass every collision (counter 0): the first one's
                        // state is the post-selected state the shots are sampled from, and the run
                        // count gives the unbiased pass-probability estimate 1/(runs − 1).
                        let passedEveryCollision (state: QuantumState) =
                            state
                            |> QuantumState.foldOutcomes
                                (fun acc bit p -> if layout.Counter |> Array.forall (fun q -> bit q = 0) then acc + p else acc)
                                0.0
                            |> Option.exists (fun p -> p > 0.5)

                        let! executed =
                            if refuses then
                                wholeCircuit ()
                            else
                                task {
                                    let needed, passed =
                                        if reuse then 2, passedEveryCollision else 1, (fun _ -> true)

                                    match!
                                        runUntilPassed stepped passed needed (max 2 shots) cancellationToken
                                    with
                                    | Error e when UnifiedBackend.isIncrementalUnsupported e -> return! wholeCircuit ()
                                    | other -> return other |> Result.map (fun (s, runs) -> s, false, runs)
                                }

                        match executed with
                        | Error e -> return Error e
                        | Ok(state, whole, runs) ->
                            // Every shot a device recorded; `shots` samples of a computed state.
                            let measured =
                                QuantumState.recordedShots state
                                |> Option.defaultWith (fun () -> QuantumState.measure state shots)

                            let read = readout layout measured
                            let keptFraction = float read.Kept / float (max 1 measured.Length)
                            let passEstimate = if reuse && not whole then 1.0 / float (runs - 1) else 1.0

                            if read.Kept = 0 then
                                return
                                    Error(
                                        QuantumError.OperationError(
                                            "QuantumLatticeBoltzmann",
                                            $"none of {measured.Length} shots passed post-selection; run more shots or fewer steps"
                                        )
                                    )
                            else
                                return
                                    Ok
                                        {
                                            Concentration =
                                                {
                                                    Shape = layout.Shape
                                                    Boundaries = problem.Boundaries
                                                    Density = read.Density
                                                    Mass = layout.Mass
                                                }
                                            Shots = measured.Length
                                            KeptShots = read.Kept
                                            SuccessProbability = keptFraction * passEstimate
                                            Qubits = layout.TotalQubits
                                            Gates = List.length circuit.Gates
                                            Collisions = layout.Collisions
                                            BackendName = backend.Name
                                            WholeCircuit = whole
                                            Trajectories = runs
                                        }
        }
