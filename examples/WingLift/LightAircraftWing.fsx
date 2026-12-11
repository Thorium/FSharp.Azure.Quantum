// ==============================================================================
// Light Aircraft Wing: Lift by Potential Flow on the HHL Linear-System Algorithm
// ==============================================================================
// How much lift does a wing make? The wingLift builder takes the wing in
// physical units (section, chord, span, angle of attack, airspeed), forms the
// panel equations of thin-airfoil theory, and solves them with HHL. The result
// is compared with the same equations solved classically and with the closed
// form of thin-airfoil theory, then the circuit is sized for finer panellings.
//
// Usage:
//   dotnet fsi --define:LOCAL_BUILD LightAircraftWing.fsx                 (defaults)
//   dotnet fsi --define:LOCAL_BUILD LightAircraftWing.fsx -- --help       (show options)
//   dotnet fsi --define:LOCAL_BUILD LightAircraftWing.fsx -- --airfoil 4412 --angle 2
//   dotnet fsi --define:LOCAL_BUILD LightAircraftWing.fsx -- --mass 1100
//
// References:
//   [1] Katz, Plotkin, "Low-Speed Aerodynamics", 2nd ed., Cambridge (2001), ch. 5 and 11
//       (thin-airfoil theory, lumped-vortex element)
//   [2] Anderson, "Fundamentals of Aerodynamics", McGraw-Hill, ch. 4 and 5
//       (Kutta–Joukowski theorem, Prandtl lifting line)
//   [3] Harrow, Hassidim, Lloyd, "Quantum algorithm for linear systems of equations",
//       Phys. Rev. Lett. 103, 150502 (2009)
// ==============================================================================

// The library comes from NuGet; `dotnet fsi --define:LOCAL_BUILD <script>` uses the repo's Debug build.
#if LOCAL_BUILD
#r "../../src/FSharp.Azure.Quantum/bin/Debug/net10.0/FSharp.Azure.Quantum.dll"
#else
#r "nuget: FSharp.Azure.Quantum"
#endif

#load "../_common/Cli.fs"

open System
open FSharp.Azure.Quantum.Examples.Common
open FSharp.Azure.Quantum.Business.WingLift
open FSharp.Azure.Quantum.Backends.LocalBackend

// ==============================================================================
// CLI ARGUMENT PARSING
// ==============================================================================

let argv = fsi.CommandLineArgs |> Array.skip 1
let args = Cli.parse argv

Cli.exitIfHelp
    "LightAircraftWing.fsx"
    "Lift of a wing by potential flow, solved with the HHL linear-system algorithm."
    [
        {
            Cli.OptionSpec.Name = "airfoil"
            Description = "NACA four-digit section"
            Default = Some "2412"
        }
        {
            Cli.OptionSpec.Name = "angle"
            Description = "Angle of attack (degrees)"
            Default = Some "4"
        }
        {
            Cli.OptionSpec.Name = "airspeed"
            Description = "Airspeed (m/s)"
            Default = Some "60"
        }
        {
            Cli.OptionSpec.Name = "chord"
            Description = "Chord (m)"
            Default = Some "1.5"
        }
        {
            Cli.OptionSpec.Name = "span"
            Description = "Span (m)"
            Default = Some "10"
        }
        {
            Cli.OptionSpec.Name = "mass"
            Description = "Aircraft mass to carry (kg)"
            Default = Some "1100"
        }
        {
            Cli.OptionSpec.Name = "panels"
            Description = "Panels along the chord (power of 2)"
            Default = Some "4"
        }
        {
            Cli.OptionSpec.Name = "qubits"
            Description = "Qubits of the HHL eigenvalue register"
            Default = Some "6"
        }
    ]
    args

let section = Naca4(Cli.getOr "airfoil" "2412" args)
let angle = Cli.getFloatOr "angle" 4.0 args
let speed = Cli.getFloatOr "airspeed" 60.0 args
let chordLength = Cli.getFloatOr "chord" 1.5 args
let spanLength = Cli.getFloatOr "span" 10.0 args
let mass = Cli.getFloatOr "mass" 1100.0 args
let panelCount = Cli.getIntOr "panels" 4 args
let register = Cli.getIntOr "qubits" 6 args

let fail (message: string) =
    eprintfn "%s" message
    exit 1

let orFail result =
    match result with
    | Ok value -> value
    | Error(e: FSharp.Azure.Quantum.Core.QuantumError) -> fail e.Message

// ==============================================================================
// THE WING, IN PHYSICAL UNITS
// ==============================================================================

let wingAt (degrees: float) (panelsAlongChord: int) (eigenvalueRegister: int) =
    wingLift {
        airfoil section
        chord chordLength
        span spanLength
        angleOfAttack degrees
        airspeed speed
        panels panelsAlongChord
        eigenvalueQubits eigenvalueRegister
        backend (LocalBackend())
    }
    |> orFail

let problem = wingAt angle panelCount register
let sized = estimate problem |> orFail

printfn "Wing:     %A, chord %g m, span %g m, %g° at %g m/s (Mach %.2f)" section chordLength spanLength angle speed problem.Mach
printfn "Circuit:  %d qubits (%d eigenvalue, %d solution, 1 ancilla), %d gates" sized.Qubits sized.EigenvalueQubits sized.SolutionQubits sized.Gates
printfn "Matrix:   %d × %d panel equations, condition number %.2f" problem.Panels problem.Panels sized.ConditionNumber

// ==============================================================================
// QUANTUM RUN AGAINST THE CLASSICAL REFERENCE
// ==============================================================================

let reference = classicalReference problem |> orFail
let solution = solve problem |> orFail

printfn ""
printfn "                           quantum    classical"
printfn "Section lift coefficient   %7.4f    %7.4f" solution.Loads.SectionLiftCoefficient reference.SectionLiftCoefficient
printfn "Moment about c/4           %7.4f    %7.4f" solution.Loads.MomentCoefficient reference.MomentCoefficient

match solution.Loads.Wing, reference.Wing with
| ValueSome quantum, ValueSome classical ->
    printfn "Wing lift coefficient      %7.4f    %7.4f" quantum.LiftCoefficient classical.LiftCoefficient
    printfn "Lift (N)                   %7.0f    %7.0f" quantum.Lift classical.Lift
    printfn "Induced drag (N)           %7.0f    %7.0f" quantum.InducedDrag classical.InducedDrag
    let weight = mass * 9.81
    printfn ""
    printfn "Weight of %g kg: %.0f N. The wing carries %.0f%% of it at this speed and angle." mass weight (100.0 * quantum.Lift / weight)
| _ -> ()

printfn "Residual of the panel equations: %.3f; post-selection %.3f" solution.Residual solution.SuccessProbability

// ==============================================================================
// LIFT CURVE
// ==============================================================================

// Thin-airfoil theory gives a straight line of slope 2π per radian through the
// zero-lift angle. Each point is one HHL run on the same matrix: only the
// right-hand side changes with the angle.
printfn ""
printfn "Lift curve (section):"
printfn "  %5s %9s %9s" "angle" "quantum" "classical"

for degrees in [ -2.0; 0.0; 2.0; 4.0; 6.0; 8.0 ] do
    let point = wingAt degrees panelCount register
    let quantum = (solve point |> orFail).Loads.SectionLiftCoefficient
    let classical = (classicalReference point |> orFail).SectionLiftCoefficient
    printfn "  %5.1f %9.4f %9.4f" degrees quantum classical

// ==============================================================================
// PRECISION AND SIZING
// ==============================================================================

// The eigenvalue register sets the precision of phase estimation: each added
// qubit halves the bin width and roughly quadruples the gates.
printfn ""
printfn "Eigenvalue qubits (%d panels):" panelCount
printfn "  %6s %7s %9s %9s %9s" "qubits" "total" "gates" "c_l" "residual"

for k in [ 4; 5; 6; 7 ] do
    let point = wingAt angle panelCount k
    let size = estimate point |> orFail
    let run = solve point |> orFail
    printfn "  %6d %7d %9d %9.4f %9.3f" k size.Qubits size.Gates run.Loads.SectionLiftCoefficient run.Residual

// More panels resolve the camber line better; the solution register grows with
// log2 of the panel count. On hardware without state access the signs come from
// one extra circuit per solution qubit.
printfn ""
printfn "Panels (%d eigenvalue qubits, estimate only):" register
printfn "  %6s %7s %9s %9s %10s" "panels" "qubits" "gates" "circuits" "c_l (ref)"

for n in [ 4; 8; 16; 32 ] do
    let point = wingAt angle n register
    let size = estimate point |> orFail
    let classical = (classicalReference point |> orFail).SectionLiftCoefficient
    printfn "  %6d %7d %9d %9d %10.4f" n size.Qubits size.Gates size.CircuitsOnHardware classical
