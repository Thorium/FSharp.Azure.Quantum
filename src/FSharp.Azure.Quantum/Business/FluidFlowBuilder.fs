namespace FSharp.Azure.Quantum.Business

open System
open System.Threading
open System.Threading.Tasks
open FSharp.Azure.Quantum
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Core.BackendAbstraction
open FSharp.Azure.Quantum.Algorithms

/// Quantum fluid-flow simulation in physical units: a scalar (heat, a pollutant, a dye)
/// spreading by diffusion and carried by a uniform flow, in 1, 2 or 3 dimensions.
///
/// The engineer states the domain, the grid, the diffusivity, the flow velocity, the duration
/// and the release; the builder picks the lattice, the time step and the relaxation rate,
/// checks the stability limits in physical terms, and runs the quantum lattice Boltzmann
/// circuit (QuantumLatticeBoltzmann) on the chosen backend: the local simulator gate by
/// gate, or a cloud target (IonQ, Quantinuum, Rigetti, IQM, Atom Computing) as one job.
/// `estimate` reports the circuit's qubits and gates before anything runs, and
/// `classicalReference` computes the same lattice dynamics classically for validation.
///
/// Time step: by default the largest number of steps that keeps the populations non-negative
/// (relaxation rate ω closest to 1, the most accurate choice). The equilibrium carries the
/// flow's u², so the diffusivity along each axis is the one stated at any flow speed. The flow
/// must leave every population non-negative, which bounds the cell Péclet number |u|·Δx/D by a
/// value that depends on the lattice and the flow direction; a finer grid lowers it.
///
/// EXAMPLE USAGE:
///   let problem =
///       fluidFlow {
///           domain [ 1.0; 1.0 ]                   // metres
///           cells [ 16; 16 ]
///           diffusivity 0.002                     // m²/s
///           velocity [ 0.01; 0.0 ]                // m/s
///           duration 10.0                         // s
///           release (GaussianPlume([| 0.3; 0.5 |], [| 0.08; 0.08 |], 1.0))
///           backend (LocalBackend())
///       }
///   // estimate problem, then: let! solution = FluidFlow.solveAsync problem ct
module FluidFlow =

    type Lattice = QuantumLatticeBoltzmann.Lattice
    type Boundary = QuantumLatticeBoltzmann.Boundary

    /// What is in the domain at time zero. Positions and lengths in metres.
    type Release =
        /// `amount` released in the cell containing `position`.
        | PointRelease of position: float[] * amount: float
        /// Gaussian concentration: `peak` at `centre`, standard deviation `width` per axis.
        | GaussianPlume of centre: float[] * width: float[] * peak: float
        /// Uniform `concentration` in the box lower ≤ x < upper.
        | Slab of lower: float[] * upper: float[] * concentration: float
        /// Concentration as a function of position, sampled at cell centres.
        | Concentration of (float[] -> float)
        /// Concentration of every cell, index x₀ + N₀·(x₁ + N₁·x₂).
        | CellValues of float[]

    type FlowConfig =
        {
            /// Length of the domain along each axis (m).
            Domain: float[]
            /// Cells along each axis, each a power of 2.
            Cells: int[]
            /// Boundary of each axis; periodic when not given.
            Boundaries: Boundary[] option
            /// Diffusivity D (m²/s), positive.
            Diffusivity: float
            /// Uniform flow velocity (m/s); at rest when not given.
            Velocity: float[] option
            /// Simulated time (s).
            Duration: float
            /// Time steps; when not given, the most steps that keep ω ≤ 1.
            TimeSteps: int option
            /// Velocity set; D1Q2, D2Q4 or D3Q6 when not given.
            Lattice: Lattice option
            Release: Release option
            /// Reuse the collision ancillas with mid-circuit resets (QuantumLatticeBoltzmann.Problem.AncillaReuse).
            AncillaReuse: bool
            /// Shots on a simulator (a sampling backend measures its own shot count).
            Shots: int
            Backend: IQuantumBackend voption
        }

    /// A validated flow problem with its lattice-unit form.
    type FlowProblem =
        {
            /// The same problem in lattice units, as QuantumLatticeBoltzmann runs it.
            LatticeProblem: QuantumLatticeBoltzmann.Problem
            /// Δx (m).
            CellSize: float
            /// Δt (s).
            TimeStep: float
            Duration: float
            Diffusivity: float
            Velocity: float[]
            /// |u|·Δx/D along the fastest axis.
            CellPeclet: float
            /// Concentration represented by one lattice unit of the field.
            ConcentrationScale: float
            Shots: int
            Backend: IQuantumBackend voption
        }

    type FlowSolution =
        {
            /// Concentration per cell at the end time.
            Field: QuantumLatticeBoltzmann.FlowField
            CellSize: float
            Time: float
            /// Centre of mass (m) per axis.
            Centroid: float[]
            /// Standard deviation of the concentration (m) per axis.
            Spread: float[]
            /// Total amount: Σ concentration × cell volume.
            Amount: float
            /// The quantum run: shots, post-selection, qubits, gates, backend.
            Run: QuantumLatticeBoltzmann.QlbmResult
        }

    // ========================================================================
    // PROBLEM SET-UP
    // ========================================================================

    let private validationError field reason =
        Error(QuantumError.ValidationError(field, reason))

    let private isPowerOfTwo (n: int) = n >= 2 && (n &&& (n - 1)) = 0
    let private log2 (n: int) = Seq.find (fun k -> (1 <<< k) = n) (seq { 1..30 })

    /// Most cells along one axis for a plume or slab, and in all for a concentration or cell
    /// values release: each is prepared with O(cells) rotations.
    [<Literal>]
    let MaxProfileCells = QuantumLatticeBoltzmann.MaxDenseCells

    /// Initial field in lattice form and the concentration of one lattice unit.
    let private initialField
        (release: Release)
        (dx: float)
        (cells: int[])
        (boundaries: Boundary[])
        : Result<QuantumLatticeBoltzmann.InitialField * float, QuantumError> =
        let dims = cells.Length
        let centre (x: int) = (float x + 0.5) * dx
        let lengthOk (v: float[]) = v.Length = dims
        let widestAxis = Array.max cells
        let lengths = cells |> Array.map (fun n -> float n * dx)

        match release with
        | GaussianPlume _
        | Slab _ when widestAxis > MaxProfileCells ->
            validationError
                "Release"
                $"a plume or slab takes O(cells) gates per axis, so at most {MaxProfileCells} cells per axis (got {widestAxis}); a point release takes O(log cells)"
        | PointRelease(position, amount) ->
            if not (lengthOk position) then
                validationError "Release" $"the position needs {dims} coordinates"
            elif not (amount > 0.0) then
                validationError "Release" "the amount must be positive"
            elif Array.exists2 (fun p length -> not (p >= 0.0 && p < length)) position lengths then
                validationError
                    "Release"
                    $"the position %A{position} m lies outside the domain %A{lengths} m"
            else
                // Clamped for rounding only: a position just inside the far edge can floor to the cell count.
                let cell =
                    Array.init dims (fun d -> int (floor (position[d] / dx)) |> max 0 |> min (cells[d] - 1))

                Ok(QuantumLatticeBoltzmann.PointSource cell, amount / (dx ** float dims))
        | GaussianPlume(c, width, peak) ->
            if not (lengthOk c && lengthOk width) then
                validationError "Release" $"centre and width need {dims} values each"
            elif width |> Array.exists (fun w -> not (w > 0.0)) || not (peak > 0.0) then
                validationError "Release" "widths and peak must be positive"
            else
                let profiles =
                    Array.init dims (fun d ->
                        let length = float cells[d] * dx

                        Array.init cells[d] (fun x ->
                            let r = centre x - c[d]

                            let r =
                                match boundaries[d] with
                                | QuantumLatticeBoltzmann.Periodic -> r - length * Math.Round(r / length)
                                | QuantumLatticeBoltzmann.NoFlux -> r

                            exp (-(r * r) / (2.0 * width[d] * width[d]))))

                Ok(QuantumLatticeBoltzmann.Profiles profiles, peak)
        | Slab(lower, upper, concentration) ->
            if not (lengthOk lower && lengthOk upper) then
                validationError "Release" $"lower and upper corners need {dims} values each"
            elif not (concentration > 0.0) then
                validationError "Release" "the concentration must be positive"
            else
                let profiles =
                    Array.init dims (fun d ->
                        Array.init cells[d] (fun x ->
                            if centre x >= lower[d] && centre x < upper[d] then 1.0 else 0.0))

                if profiles |> Array.exists (Array.forall ((=) 0.0)) then
                    validationError "Release" "the slab contains no cell centre"
                else
                    Ok(QuantumLatticeBoltzmann.Profiles profiles, concentration)
        | Concentration f ->
            let total = cells |> Array.fold (fun acc n -> acc * int64 n) 1L

            if total > int64 MaxProfileCells then
                validationError
                    "Release"
                    $"a concentration field takes O(cells) gates, so at most {MaxProfileCells} cells (got {total}); a plume, slab or point release prepares axis by axis"
            else
                let values =
                    Array.init (int total) (fun index ->
                        let cell = QuantumLatticeBoltzmann.cellOf cells (int64 index)
                        f (cell |> Array.map centre))

                Ok(QuantumLatticeBoltzmann.Field values, 1.0)
        | CellValues values -> Ok(QuantumLatticeBoltzmann.Field values, 1.0)

    /// Validate `config` and map it to lattice units.
    let problemOf (config: FlowConfig) : QuantumResult<FlowProblem> =
        let dims = config.Cells.Length

        let boundaries =
            config.Boundaries
            |> Option.defaultValue (Array.create dims QuantumLatticeBoltzmann.Periodic)

        let velocity = config.Velocity |> Option.defaultValue (Array.zeroCreate dims)

        let lattice =
            match config.Lattice with
            | Some l -> ValueSome l
            | None -> QuantumLatticeBoltzmann.defaultLattice dims

        match lattice with
        | ValueNone -> validationError "Cells" $"1, 2 or 3 axes, got {dims}"
        | ValueSome lattice ->
            let model = QuantumLatticeBoltzmann.latticeModel lattice

            if model.Dimensions <> dims then
                validationError "Lattice" $"{lattice} has {model.Dimensions} axes, the grid {dims}"
            elif config.Domain.Length <> dims then
                validationError "Domain" $"needs one length per axis ({dims}), got {config.Domain.Length}"
            elif config.Cells |> Array.exists (isPowerOfTwo >> not) then
                validationError "Cells" $"each axis needs a power of 2 cells (2, 4, 8, …), got %A{config.Cells}"
            elif config.Domain |> Array.exists (fun l -> not (l > 0.0)) then
                validationError "Domain" "lengths must be positive"
            elif boundaries.Length <> dims || velocity.Length <> dims then
                validationError "Boundaries" $"boundaries and velocity need one entry per axis ({dims})"
            elif not (config.Diffusivity > 0.0) then
                validationError "Diffusivity" "must be positive"
            elif not (config.Duration > 0.0) then
                validationError "Duration" "must be positive"
            elif config.Shots < 1 then
                validationError "Shots" "at least one shot"
            else
                let dx = config.Domain[0] / float config.Cells[0]

                let uniform =
                    Array.forall2 (fun (l: float) n -> abs (l / float n - dx) <= 1e-9 * dx) config.Domain config.Cells

                if not uniform then
                    validationError
                        "Cells"
                        $"cells must be square: domain/cells gives %A{Array.map2 (fun (l: float) n -> l / float n) config.Domain config.Cells} m"
                else
                    let d = config.Diffusivity
                    let speed = velocity |> Array.sumBy (fun u -> u * u) |> sqrt
                    let peclet = (velocity |> Array.map abs |> Array.max) * dx / d

                    // Flow in cells per step at the shortest time step that keeps ω ≤ 1, on cells of `size`.
                    let flowAtFullRelaxation (size: float) =
                        let dLattice = QuantumLatticeBoltzmann.minDiffusivity lattice (speed * size / d)
                        velocity |> Array.map (fun u -> u * dLattice * size / d)

                    // The lattice carries a flow that leaves every population non-negative and
                    // something to diffuse (κ > 0).
                    let carries (flow: float[]) =
                        QuantumLatticeBoltzmann.diffusionSpeedSquared lattice flow > 0.0
                        && QuantumLatticeBoltzmann.isRealisable lattice flow

                    let stableStep = QuantumLatticeBoltzmann.minDiffusivity lattice (speed * dx / d) * dx * dx / d
                    let maxSteps = int (floor (config.Duration / stableStep + 1e-9))
                    let steps = config.TimeSteps |> Option.defaultValue maxSteps
                    let flowOver (n: int) = velocity |> Array.map (fun u -> u * config.Duration / float n / dx)

                    if maxSteps < 1 then
                        validationError
                            "Duration"
                            $"{config.Duration} s is shorter than one stable time step ({stableStep} s) at Δx = {dx} m; use more cells or a longer duration"
                    elif steps < 1 then
                        validationError "TimeSteps" $"at least one step, got {steps}"
                    elif steps > maxSteps then
                        validationError "TimeSteps" $"at most {maxSteps} steps keep the populations non-negative, got {steps}"
                    elif not (carries (flowOver steps)) then
                        let fastest = flowOver steps |> Array.map abs |> Array.max

                        if config.TimeSteps.IsSome && carries (flowOver maxSteps) then
                            validationError
                                "TimeSteps"
                                $"{steps} steps move the flow {fastest:G3} cells per step, too fast for {lattice}; use more steps (at most {maxSteps})"
                        elif carries (flowAtFullRelaxation dx) then
                            // Only the whole number of steps stands in the way.
                            validationError
                                "Duration"
                                $"{config.Duration} s gives {maxSteps} time steps, which move the flow {fastest:G3} cells per step, too fast for {lattice}; use a longer duration or more cells"
                        else
                            let rec largestCellSize (fits: float) (fails: float) (halvings: int) =
                                if halvings = 0 then
                                    fits
                                else
                                    let middle = (fits + fails) / 2.0

                                    if carries (flowAtFullRelaxation middle) then
                                        largestCellSize middle fails (halvings - 1)
                                    else
                                        largestCellSize fits middle (halvings - 1)

                            validationError
                                "Velocity"
                                $"cell Péclet number |u|·Δx/D = {peclet:F3} is too high for {lattice}; use more cells (Δx at most about {largestCellSize 0.0 dx 50:G3} m)"
                    else
                        match config.Release with
                        | None -> validationError "Release" "state what is in the domain at time zero"
                        | Some release ->
                            match initialField release dx config.Cells boundaries with
                            | Error e -> Error e
                            | Ok(initial, scale) ->
                                let dt = config.Duration / float steps
                                let flow = flowOver steps
                                let dLattice = d * dt / (dx * dx)

                                let omega =
                                    1.0 / (dLattice / QuantumLatticeBoltzmann.diffusionSpeedSquared lattice flow + 0.5)

                                let latticeProblem: QuantumLatticeBoltzmann.Problem =
                                    {
                                        Lattice = lattice
                                        AxisQubits = config.Cells |> Array.map log2
                                        Boundaries = boundaries
                                        // Exactly 1 when only rounding separates it: one ancilla per collision.
                                        Relaxation = if omega > 1.0 - 1e-9 then 1.0 else omega
                                        Velocity = flow
                                        Steps = steps
                                        Initial = initial
                                        AncillaReuse = config.AncillaReuse
                                    }

                                // Lattice-level checks (initial field shape, wall velocity, …).
                                QuantumLatticeBoltzmann.validate latticeProblem
                                |> Result.map (fun _ ->
                                    {
                                        LatticeProblem = latticeProblem
                                        CellSize = dx
                                        TimeStep = dt
                                        Duration = config.Duration
                                        Diffusivity = d
                                        Velocity = velocity
                                        CellPeclet = peclet
                                        ConcentrationScale = scale
                                        Shots = config.Shots
                                        Backend = config.Backend
                                    })

    // ========================================================================
    // RESOURCES, REFERENCE AND RUN
    // ========================================================================

    type FlowEstimate =
        {
            /// The circuit as configured (with or without ancilla reuse).
            Resources: QuantumLatticeBoltzmann.ResourceEstimate
            TimeSteps: int
            /// Width with fresh ancillas for every collision.
            QubitsWithoutReuse: int
            /// Width with one reused set of ancillas and a failure counter (mid-circuit resets).
            QubitsWithReuse: int
            /// Why the problem's backend cannot run the circuit; None when it can or none is set.
            BackendLimit: string option
        }

    /// Qubits, gates and post-selection bounds of the circuit, checked against the problem's
    /// backend when one is set, and its width both with and without ancilla reuse. Counts
    /// the circuit part by part; runs nothing.
    let estimate (problem: FlowProblem) : QuantumResult<FlowEstimate> =
        let lattice = problem.LatticeProblem

        let widthWith reuse =
            QuantumLatticeBoltzmann.qubits { lattice with AncillaReuse = reuse }

        result {
            let! resources = QuantumLatticeBoltzmann.estimate lattice
            let! without = widthWith false
            let! withReuse = widthWith true

            return
                {
                    Resources = resources
                    TimeSteps = lattice.Steps
                    QubitsWithoutReuse = without
                    QubitsWithReuse = withReuse
                    BackendLimit =
                        match problem.Backend with
                        | ValueSome b -> UnifiedBackend.runnableQubitsReason "Flow circuit" resources.Qubits b
                        | ValueNone -> None
                }
        }

    /// The same lattice dynamics computed classically: concentration per cell, for checking a
    /// quantum solution. Never used in place of one.
    let classicalReference (problem: FlowProblem) : QuantumResult<float[]> =
        QuantumLatticeBoltzmann.classicalReference problem.LatticeProblem
        |> Result.map (Array.map (fun c -> c * problem.ConcentrationScale))

    /// Concentration at `position` (m): the value of the cell containing it.
    let concentrationAt (position: float[]) (solution: FlowSolution) : float =
        let cell =
            Array.init solution.Field.Shape.Length (fun d ->
                int (floor (position[d] / solution.CellSize))
                |> max 0
                |> min (solution.Field.Shape[d] - 1))

        QuantumLatticeBoltzmann.densityAt cell solution.Field

    /// Amount (concentration × volume) in the box lower ≤ x < upper (m), by cell centres.
    let amountIn (lower: float[]) (upper: float[]) (solution: FlowSolution) : float =
        let dx = solution.CellSize
        let toCell (x: float) = int (ceil (x / dx - 0.5))
        let volume = dx ** float solution.Field.Shape.Length

        volume
        * QuantumLatticeBoltzmann.massIn (Array.map toCell lower) (Array.map toCell upper) solution.Field

    /// ‖quantum − reference‖₂ / ‖reference‖₂ over all cells.
    let relativeError (reference: float[]) (solution: FlowSolution) : float =
        let diff, norm =
            reference
            |> Array.indexed
            |> Array.fold
                (fun (diff, norm) (index, r) ->
                    let q = solution.Field.Density |> Map.tryFind (int64 index) |> Option.defaultValue 0.0
                    (diff + (q - r) * (q - r), norm + r * r))
                (0.0, 0.0)

        sqrt (diff / norm)

    /// Run the flow on the problem's backend.
    let solveAsync (problem: FlowProblem) (cancellationToken: CancellationToken) : Task<QuantumResult<FlowSolution>> =
        match problem.Backend with
        | ValueNone -> Task.FromResult(validationError "Backend" "Quantum Backend must be specified")
        | ValueSome backend ->
            task {
                let! run = QuantumLatticeBoltzmann.runAsync problem.LatticeProblem problem.Shots backend cancellationToken

                return
                    run
                    |> Result.map (fun run ->
                        let raw = run.Concentration
                        let scale = problem.ConcentrationScale
                        let dx = problem.CellSize
                        let dims = raw.Shape.Length

                        let field =
                            { raw with
                                Density = raw.Density |> Map.map (fun _ c -> c * scale)
                                Mass = raw.Mass * scale
                            }

                        {
                            Field = field
                            CellSize = dx
                            Time = problem.Duration
                            Centroid =
                                Array.init dims (fun d -> (QuantumLatticeBoltzmann.centroid d field + 0.5) * dx)
                            Spread = Array.init dims (fun d -> QuantumLatticeBoltzmann.spread d field * dx)
                            Amount = field.Mass * (dx ** float dims)
                            Run = run
                        })
            }

    // ========================================================================
    // COMPUTATION EXPRESSION BUILDER
    // ========================================================================

    type FluidFlowBuilder() =

        member _.Yield(_) : FlowConfig =
            {
                Domain = [||]
                Cells = [||]
                Boundaries = None
                Diffusivity = 0.0
                Velocity = None
                Duration = 0.0
                TimeSteps = None
                Lattice = None
                Release = None
                AncillaReuse = false
                Shots = 10_000
                Backend = ValueNone
            }

        member _.Delay(f: unit -> FlowConfig) = f

        /// The validated problem; run it with FluidFlow.solveAsync, size it with FluidFlow.estimate.
        member _.Run(f: unit -> FlowConfig) : QuantumResult<FlowProblem> = problemOf (f ())

        /// Length of the domain along each axis (m).
        [<CustomOperation("domain")>]
        member _.Domain(config: FlowConfig, lengths: float list) = { config with Domain = Array.ofList lengths }

        /// Cells along each axis (powers of 2, square cells).
        [<CustomOperation("cells")>]
        member _.Cells(config: FlowConfig, cells: int list) = { config with Cells = Array.ofList cells }

        /// Boundary of each axis: Periodic or NoFlux (walls; no flow along that axis).
        [<CustomOperation("boundaries")>]
        member _.Boundaries(config: FlowConfig, boundaries: Boundary list) =
            { config with
                Boundaries = Some(Array.ofList boundaries)
            }

        /// Diffusivity (m²/s).
        [<CustomOperation("diffusivity")>]
        member _.Diffusivity(config: FlowConfig, d: float) = { config with Diffusivity = d }

        /// Uniform flow velocity (m/s), one component per axis.
        [<CustomOperation("velocity")>]
        member _.Velocity(config: FlowConfig, u: float list) =
            { config with
                Velocity = Some(Array.ofList u)
            }

        /// Simulated time (s).
        [<CustomOperation("duration")>]
        member _.Duration(config: FlowConfig, t: float) = { config with Duration = t }

        [<CustomOperation("timeSteps")>]
        member _.TimeSteps(config: FlowConfig, n: int) = { config with TimeSteps = Some n }

        [<CustomOperation("lattice")>]
        member _.Lattice(config: FlowConfig, lattice: Lattice) = { config with Lattice = Some lattice }

        [<CustomOperation("release")>]
        member _.Release(config: FlowConfig, release: Release) = { config with Release = Some release }

        /// Reuse the collision ancillas: width grows with log(steps) instead of steps. Needs
        /// mid-circuit reset: Rigetti, Quantinuum, Atom Computing, IQM, or a simulator.
        [<CustomOperation("ancillaReuse")>]
        member _.AncillaReuse(config: FlowConfig, reuse: bool) = { config with AncillaReuse = reuse }

        [<CustomOperation("shots")>]
        member _.Shots(config: FlowConfig, n: int) = { config with Shots = n }

        [<CustomOperation("backend")>]
        member _.Backend(config: FlowConfig, b: IQuantumBackend) = { config with Backend = ValueSome b }

    let fluidFlow = FluidFlowBuilder()
