namespace FSharp.Azure.Quantum.Business

open System
open System.Numerics
open System.Threading
open System.Threading.Tasks
open FSharp.Azure.Quantum
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Core.BackendAbstraction
open FSharp.Azure.Quantum.Backends
open FSharp.Azure.Quantum.Algorithms
open FSharp.Azure.Quantum.Algorithms.HHLTypes

/// Lift of a wing in physical units, by potential flow solved with the HHL linear-system
/// algorithm.
///
/// The engineer states the airfoil, the chord, the span, the angle of attack and the airspeed;
/// the builder forms the panel equations, runs HHL on the chosen backend and returns the lift
/// coefficient, the pitching moment, the lift in newtons and the induced drag.
///
/// Model: thin-airfoil theory by the lumped-vortex panel method. The camber line is cut into N
/// panels, each with a vortex at its quarter point; no flow may cross the camber line at each
/// panel's three-quarter point. That is a linear system for the N vortex strengths, and the
/// lift is ρ·V·ΣΓ (Kutta–Joukowski). A finite wing is corrected by Prandtl's lifting line with
/// elliptical loading: C_L = c_l / (1 + 2/AR).
///
/// Linear system: listing the vortices from the trailing edge forward makes the matrix
/// symmetric, H_ij = 1/(i + j − N + 3/2), so HHL takes it without a Hermitian embedding. H
/// depends on the panel count alone; the airfoil and the angle of attack enter through the
/// right-hand side. Its condition number is about 2 to 3, so a few eigenvalue qubits suffice.
///
/// Readout: HHL gives the solution's direction with its signs (amplitudes on a simulator,
/// interference circuits on cloud hardware: HHL.executeWithRelativePhases). Its length is the
/// one that best satisfies the panel equations, one matrix–vector product, and `Residual`
/// says how well they are satisfied.
///
/// Limits: attached, incompressible, inviscid flow. No stall (angles of attack up to 15°), no
/// compressibility (up to Mach 0.3), no viscous drag, and thickness does not change the lift.
///
/// EXAMPLE USAGE:
///   let problem =
///       wingLift {
///           airfoil (Naca4 "2412")
///           chord 1.5                   // m
///           span 10.0                   // m
///           angleOfAttack 4.0           // degrees
///           airspeed 60.0               // m/s
///           backend (LocalBackend())
///       }
///   // estimate problem, then: WingLift.solve problem
module WingLift =

    /// Shape of the wing section's camber line.
    type Airfoil =
        /// No camber: a flat plate (also any symmetric section, in thin-airfoil theory).
        | FlatPlate
        /// NACA four-digit section, e.g. "2412": 2% camber at 40% chord (the last two digits
        /// are the thickness, which thin-airfoil theory does not use).
        | Naca4 of code: string
        /// Slope dz/dx of the camber line as a function of x/c in [0, 1].
        | CamberSlope of (float -> float)

    type LiftConfig =
        {
            Airfoil: Airfoil option
            /// Chord length (m).
            Chord: float
            /// Wing span (m); section results only when not given.
            Span: float voption
            /// Angle of attack (degrees).
            AngleOfAttack: float
            /// Airspeed (m/s).
            Airspeed: float
            /// Air density (kg/m³).
            AirDensity: float
            /// Speed of sound (m/s), for the incompressibility check.
            SpeedOfSound: float
            /// Panels along the chord, a power of 2.
            Panels: int
            /// Qubits of the HHL eigenvalue register.
            EigenvalueQubits: int
            Backend: IQuantumBackend voption
        }

    /// A validated lift problem with its panel equations H·y = b.
    type LiftProblem =
        {
            Airfoil: Airfoil
            Chord: float
            Span: float voption
            /// Angle of attack (radians).
            AngleOfAttack: float
            Airspeed: float
            AirDensity: float
            Mach: float
            Panels: int
            EigenvalueQubits: int
            /// Panel matrix H_ij = 1/(i + j − N + 3/2): symmetric, the same for every airfoil.
            Matrix: float[,]
            /// b_i = α − dz/dx at panel i's three-quarter point.
            RightHandSide: float[]
            Backend: IQuantumBackend voption
        }

    /// Loads on a finite wing of rectangular planform (lifting line, elliptical loading).
    type WingLoads =
        {
            AspectRatio: float
            /// Planform area (m²).
            Area: float
            LiftCoefficient: float
            /// Lift (N).
            Lift: float
            InducedDragCoefficient: float
            /// Induced drag (N).
            InducedDrag: float
        }

    type Loads =
        {
            /// Section lift coefficient c_l.
            SectionLiftCoefficient: float
            /// Pitching moment coefficient about the quarter chord, nose up positive.
            MomentCoefficient: float
            /// Centre of pressure as a fraction of the chord; none at zero lift.
            CentreOfPressure: float voption
            /// Circulation of each panel's vortex, leading edge first (m²/s).
            Circulation: float[]
            /// Lift per metre of span of the section (N/m).
            LiftPerSpan: float
            /// Finite-wing loads, when the span is given.
            Wing: WingLoads voption
        }

    type LiftSolution =
        {
            Loads: Loads
            /// ‖H·y − b‖ / ‖b‖ of the solution: how well it satisfies the panel equations.
            /// More eigenvalue qubits lower it.
            Residual: float
            /// Probability that a shot passes HHL's post-selection.
            SuccessProbability: float
            Qubits: int
            EigenvalueQubits: int
            /// Whole-circuit jobs submitted (cloud hardware); 0 with state access.
            Circuits: int
            Readout: HhlReadout
            BackendName: string
        }

    // ========================================================================
    // PROBLEM SET-UP
    // ========================================================================

    /// Largest angle of attack (degrees): beyond it real sections stall, which potential flow
    /// does not model.
    [<Literal>]
    let MaxAngleOfAttack = 15.0

    /// Largest Mach number of the incompressible model.
    [<Literal>]
    let MaxMach = 0.3

    /// Most panels: HHL writes the N × N matrix as up to N(N + 1)/2 Pauli terms, and 64 panels at
    /// 6 eigenvalue qubits is already an 8-million-gate circuit.
    [<Literal>]
    let MaxPanels = 64

    let private validationError field reason =
        Error(QuantumError.ValidationError(field, reason))

    /// Camber-line slope dz/dx at x/c.
    let private camberSlope (airfoil: Airfoil) : QuantumResult<float -> float> =
        match airfoil with
        | FlatPlate -> Ok(fun _ -> 0.0)
        | CamberSlope slope -> Ok slope
        | Naca4 code ->
            if code.Length <> 4 || not (Seq.forall Char.IsAsciiDigit code) then
                validationError "Airfoil" $"a NACA four-digit code has four digits, got \"{code}\""
            else
                let m = float (int code[0] - int '0') / 100.0
                let p = float (int code[1] - int '0') / 10.0

                if m = 0.0 then
                    Ok(fun _ -> 0.0)
                elif p = 0.0 then
                    validationError "Airfoil" $"NACA {code}: a cambered section needs its camber position (second digit 1 to 9)"
                else
                    Ok(fun x ->
                        if x < p then
                            2.0 * m / (p * p) * (p - x)
                        else
                            2.0 * m / ((1.0 - p) * (1.0 - p)) * (p - x))

    /// Validate `config` and form the panel equations.
    let problemOf (config: LiftConfig) : QuantumResult<LiftProblem> =
        let isPowerOfTwo (n: int) = n >= 2 && (n &&& (n - 1)) = 0
        let positive (v: float) = v > 0.0 && Double.IsFinite v

        match config.Airfoil with
        | None -> validationError "Airfoil" "state the wing section, e.g. Naca4 \"2412\" or FlatPlate"
        | Some airfoil ->
            if not (positive config.Chord) then
                validationError "Chord" "must be positive"
            elif config.Span |> ValueOption.exists (positive >> not) then
                validationError "Span" "must be positive"
            elif not (positive config.Airspeed) then
                validationError "Airspeed" "must be positive"
            elif not (positive config.AirDensity) then
                validationError "AirDensity" "must be positive"
            elif not (positive config.SpeedOfSound) then
                validationError "SpeedOfSound" "must be positive"
            elif config.Airspeed / config.SpeedOfSound > MaxMach then
                validationError
                    "Airspeed"
                    $"Mach {config.Airspeed / config.SpeedOfSound:F2} is beyond the incompressible model (up to Mach {MaxMach}, {MaxMach * config.SpeedOfSound:F0} m/s here)"
            elif not (abs config.AngleOfAttack <= MaxAngleOfAttack) then
                validationError
                    "AngleOfAttack"
                    $"{config.AngleOfAttack}° is beyond attached flow (up to {MaxAngleOfAttack}°): real sections stall, which potential flow does not model"
            elif not (isPowerOfTwo config.Panels) || config.Panels > MaxPanels then
                validationError "Panels" $"a power of 2 from 2 to {MaxPanels}, got {config.Panels}"
            elif config.EigenvalueQubits < 3 || config.EigenvalueQubits > HHL.MaxEigenvalueQubits then
                validationError
                    "EigenvalueQubits"
                    $"3 to {HHL.MaxEigenvalueQubits} qubits, got {config.EigenvalueQubits}"
            else
                camberSlope airfoil
                |> Result.bind (fun slope ->
                    let n = config.Panels
                    let alpha = config.AngleOfAttack * Math.PI / 180.0
                    let rhs = Array.init n (fun i -> alpha - slope ((float i + 0.75) / float n))

                    if rhs |> Array.exists (Double.IsFinite >> not) then
                        validationError "Airfoil" "the camber slope must be finite along the chord"
                    elif rhs |> Array.forall (fun v -> v = 0.0) then
                        validationError
                            "AngleOfAttack"
                            "an uncambered section at zero angle of attack deflects no air: the lift is zero and there is nothing to solve"
                    else
                        Ok
                            {
                                Airfoil = airfoil
                                Chord = config.Chord
                                Span = config.Span
                                AngleOfAttack = alpha
                                Airspeed = config.Airspeed
                                AirDensity = config.AirDensity
                                Mach = config.Airspeed / config.SpeedOfSound
                                Panels = n
                                EigenvalueQubits = config.EigenvalueQubits
                                Matrix = Array2D.init n n (fun i j -> 1.0 / (float (i + j - n) + 1.5))
                                RightHandSide = rhs
                                Backend = config.Backend
                            })

    // ========================================================================
    // LOADS FROM A SOLUTION OF THE PANEL EQUATIONS
    // ========================================================================

    /// Loads from y, the solution of H·y = b: y_j = N·Γ/(2π·V·c) of the vortex j panels ahead
    /// of the trailing edge.
    let private loadsOf (problem: LiftProblem) (y: float[]) : Loads =
        let n = problem.Panels
        // Γ_j/(V·c), leading edge first.
        let strength = Array.init n (fun j -> 2.0 * Math.PI * y[n - 1 - j] / float n)
        let cl = 2.0 * Array.sum strength

        let momentAboutLeadingEdge =
            -2.0 * (strength |> Array.mapi (fun j g -> g * (float j + 0.25) / float n) |> Array.sum)

        let dynamicPressure = 0.5 * problem.AirDensity * problem.Airspeed * problem.Airspeed

        let wing =
            problem.Span
            |> ValueOption.map (fun span ->
                let aspectRatio = span / problem.Chord
                let area = span * problem.Chord
                let wingCl = cl / (1.0 + 2.0 / aspectRatio)
                let inducedCd = wingCl * wingCl / (Math.PI * aspectRatio)

                {
                    AspectRatio = aspectRatio
                    Area = area
                    LiftCoefficient = wingCl
                    Lift = dynamicPressure * area * wingCl
                    InducedDragCoefficient = inducedCd
                    InducedDrag = dynamicPressure * area * inducedCd
                })

        {
            SectionLiftCoefficient = cl
            MomentCoefficient = momentAboutLeadingEdge + cl / 4.0
            CentreOfPressure =
                if abs cl > 1e-12 then
                    ValueSome(-momentAboutLeadingEdge / cl)
                else
                    ValueNone
            Circulation = strength |> Array.map (fun g -> g * problem.Airspeed * problem.Chord)
            LiftPerSpan = dynamicPressure * problem.Chord * cl
            Wing = wing
        }

    let private multiply (matrix: float[,]) (x: float[]) =
        Array.init x.Length (fun i -> x |> Array.mapi (fun j xj -> matrix[i, j] * xj) |> Array.sum)

    let private dot (a: float[]) (b: float[]) = Array.fold2 (fun acc x y -> acc + x * y) 0.0 a b

    /// The same panel equations solved classically by Gaussian elimination: the reference a
    /// quantum result is checked against. Never used in place of one.
    let classicalReference (problem: LiftProblem) : QuantumResult<Loads> =
        let n = problem.Panels

        let augmented =
            Array.init n (fun i -> Array.init (n + 1) (fun j -> if j < n then problem.Matrix[i, j] else problem.RightHandSide[i]))

        let eliminated =
            (Ok augmented, [ 0 .. n - 1 ])
            ||> List.fold (fun state column ->
                state
                |> Result.bind (fun (rows: float[][]) ->
                    let pivot = [ column .. n - 1 ] |> List.maxBy (fun r -> abs rows[r].[column])

                    if abs rows[pivot].[column] < 1e-12 then
                        Error(QuantumError.OperationError("WingLift", "the panel matrix is singular"))
                    else
                        let pivotRow = rows[pivot]

                        rows
                        |> Array.mapi (fun r row ->
                            if r = column then pivotRow
                            elif r = pivot then rows[column]
                            else row)
                        |> Array.mapi (fun r row ->
                            if r = column then
                                row
                            else
                                let factor = row[column] / pivotRow[column]
                                Array.map2 (fun value pivotValue -> value - factor * pivotValue) row pivotRow)
                        |> Ok))

        eliminated
        |> Result.map (fun rows -> loadsOf problem (Array.init n (fun i -> rows[i].[n] / rows[i].[i])))

    // ========================================================================
    // QUANTUM SOLUTION
    // ========================================================================

    let private solutionQubits (problem: LiftProblem) =
        BitOperations.Log2(uint32 problem.Panels)

    /// Qubits of the HHL circuit: eigenvalue register, solution register, one ancilla.
    let qubits (problem: LiftProblem) : int =
        problem.EigenvalueQubits + solutionQubits problem + 1

    /// HHL configuration of the panel equations, with the matrix's condition number.
    let private hhlConfig (problem: LiftProblem) : QuantumResult<HHLConfig * float> =
        result {
            let! matrix = createHermitianMatrix (problem.Matrix |> Array2D.map (fun v -> Complex(v, 0.0)))
            let! vector = createQuantumVector (problem.RightHandSide |> Array.map (fun v -> Complex(v, 0.0)))
            // Bounds on |λ| from matrix–vector products alone.
            let largest = estimateMaxEigenvalue matrix 1000 1e-9
            let smallest = estimateMinEigenvalue matrix 1000 1e-9
            // Width of one phase-register bin (HHL scales phases by 4·max |λ|).
            let bin = 4.0 * largest / float (1 <<< problem.EigenvalueQubits)

            return
                ({
                    Matrix = matrix
                    InputVector = vector
                    EigenvalueQubits = problem.EigenvalueQubits
                    SolutionQubits = solutionQubits problem
                    // Two bins below the smallest eigenvalue, so the spread of phase estimation
                    // around that eigenvalue is inverted rather than clipped.
                    InversionMethod = EigenvalueInversionMethod.ExactRotation(max bin (smallest - 2.0 * bin))
                    MinEigenvalue = bin / 2.0
                    UsePostSelection = true
                    QPEPrecision = problem.EigenvalueQubits
                 },
                 largest / smallest)
        }

    type LiftEstimate =
        {
            Qubits: int
            EigenvalueQubits: int
            SolutionQubits: int
            /// Gates of one HHL circuit as planned for the backend (the local simulator when
            /// none is set).
            Gates: int
            /// Circuits a backend without state access runs: one for the magnitudes and one per
            /// solution qubit for the signs.
            CircuitsOnHardware: int
            /// max |λ| / min |λ| of the panel matrix.
            ConditionNumber: float
            /// Why the problem's backend cannot run the circuit; None when it can or none is set.
            BackendLimit: string option
        }

    /// Qubits and gates of the HHL circuit, checked against the problem's backend when one is
    /// set. Plans the circuit; runs nothing.
    let estimate (problem: LiftProblem) : QuantumResult<LiftEstimate> =
        result {
            let! (config, conditionNumber) = hhlConfig problem
            let backend = problem.Backend |> ValueOption.defaultWith (fun () -> LocalBackendFactory.createUnified ())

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

            let! (plan, _, _, _) = HHL.plan backend intent

            let gates =
                match plan with
                | HHL.HhlPlan.ExecuteViaOps(ops, _) -> ops.Length
                | HHL.HhlPlan.ExecuteNatively _ -> 1

            return
                {
                    Qubits = qubits problem
                    EigenvalueQubits = problem.EigenvalueQubits
                    SolutionQubits = config.SolutionQubits
                    Gates = gates
                    CircuitsOnHardware = 1 + config.SolutionQubits
                    ConditionNumber = conditionNumber
                    BackendLimit =
                        match problem.Backend with
                        | ValueSome b -> UnifiedBackend.runnableQubitsReason "Lift circuit" (qubits problem) b
                        | ValueNone -> None
                }
        }

    /// Solve the panel equations with HHL on the problem's backend and return the loads.
    let solve (problem: LiftProblem) : QuantumResult<LiftSolution> =
        match problem.Backend with
        | ValueNone -> validationError "Backend" "Quantum Backend must be specified"
        | ValueSome backend ->
            result {
                let problemText =
                    $"Wing lift ({problem.Panels} panels, {problem.EigenvalueQubits} eigenvalue qubits)"

                do! UnifiedBackend.requireRunnableQubits "Qubits" problemText (qubits problem) backend
                let! (config, _) = hhlConfig problem
                let! phased = HHL.executeWithRelativePhases config backend
                let direction = phased.Result.Solution |> Array.map (fun c -> c.Real)
                let image = multiply problem.Matrix direction
                let imageNorm = dot image image

                if not (imageNorm > 1e-24) then
                    return!
                        Error(
                            QuantumError.OperationError(
                                "WingLift",
                                "HHL returned no solution amplitude (post-selection never passed); use more eigenvalue qubits"
                            )
                        )
                else
                    // HHL gives the direction of y; the length (and overall sign) that best
                    // satisfies H·y = b is ⟨H·ŷ, b⟩/‖H·ŷ‖².
                    let scale = dot image problem.RightHandSide / imageNorm
                    let y = direction |> Array.map (fun v -> scale * v)

                    let residual =
                        let difference = Array.map2 (fun hy b -> scale * hy - b) image problem.RightHandSide
                        sqrt (dot difference difference / dot problem.RightHandSide problem.RightHandSide)

                    return
                        {
                            Loads = loadsOf problem y
                            Residual = residual
                            SuccessProbability = phased.Result.SuccessProbability
                            Qubits = qubits problem
                            EigenvalueQubits = problem.EigenvalueQubits
                            Circuits = phased.Circuits
                            Readout = phased.Result.Readout
                            BackendName = backend.Name
                        }
            }

    /// `solve` on the thread pool. The token cancels before the run starts; HHL's circuits,
    /// once submitted, run to the end.
    let solveAsync (problem: LiftProblem) (cancellationToken: CancellationToken) : Task<QuantumResult<LiftSolution>> =
        Task.Run((fun () -> solve problem), cancellationToken)

    // ========================================================================
    // COMPUTATION EXPRESSION BUILDER
    // ========================================================================

    type WingLiftBuilder() =

        member _.Yield(_) : LiftConfig =
            {
                Airfoil = None
                Chord = 0.0
                Span = ValueNone
                AngleOfAttack = 0.0
                Airspeed = 0.0
                AirDensity = 1.225
                SpeedOfSound = 340.3
                Panels = 4
                EigenvalueQubits = 6
                Backend = ValueNone
            }

        member _.Delay(f: unit -> LiftConfig) = f

        /// The validated problem; run it with WingLift.solve, size it with WingLift.estimate.
        member _.Run(f: unit -> LiftConfig) : QuantumResult<LiftProblem> = problemOf (f ())

        /// Wing section: FlatPlate, Naca4 "2412", or CamberSlope.
        [<CustomOperation("airfoil")>]
        member _.Airfoil(config: LiftConfig, airfoil: Airfoil) = { config with Airfoil = Some airfoil }

        /// Chord length (m).
        [<CustomOperation("chord")>]
        member _.Chord(config: LiftConfig, c: float) = { config with Chord = c }

        /// Wing span (m): adds the finite-wing lift and induced drag.
        [<CustomOperation("span")>]
        member _.Span(config: LiftConfig, b: float) = { config with Span = ValueSome b }

        /// Angle of attack (degrees).
        [<CustomOperation("angleOfAttack")>]
        member _.AngleOfAttack(config: LiftConfig, degrees: float) = { config with AngleOfAttack = degrees }

        /// Airspeed (m/s).
        [<CustomOperation("airspeed")>]
        member _.Airspeed(config: LiftConfig, v: float) = { config with Airspeed = v }

        /// Air density (kg/m³); sea level (1.225) when not given.
        [<CustomOperation("airDensity")>]
        member _.AirDensity(config: LiftConfig, rho: float) = { config with AirDensity = rho }

        /// Speed of sound (m/s); sea level (340.3) when not given.
        [<CustomOperation("speedOfSound")>]
        member _.SpeedOfSound(config: LiftConfig, a: float) = { config with SpeedOfSound = a }

        /// Panels along the chord (a power of 2); 4 when not given.
        [<CustomOperation("panels")>]
        member _.Panels(config: LiftConfig, n: int) = { config with Panels = n }

        /// Qubits of the HHL eigenvalue register; 6 when not given. More lower the residual.
        [<CustomOperation("eigenvalueQubits")>]
        member _.EigenvalueQubits(config: LiftConfig, k: int) = { config with EigenvalueQubits = k }

        [<CustomOperation("backend")>]
        member _.Backend(config: LiftConfig, b: IQuantumBackend) = { config with Backend = ValueSome b }

    let wingLift = WingLiftBuilder()
