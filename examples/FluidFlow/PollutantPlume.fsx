// ==============================================================================
// Pollutant Plume: Quantum Lattice Boltzmann Advection–Diffusion
// ==============================================================================
// A pollutant released into a channel drifts with the flow and spreads by
// diffusion. The fluidFlow builder takes the problem in physical units
// (metres, seconds, m²/s), picks the lattice and time step, and runs the quantum
// lattice Boltzmann circuit. The result is compared with the same lattice
// dynamics computed classically and with the analytic drift and spread, then
// the circuit is sized for grids that only cloud hardware can hold.
//
// Usage:
//   dotnet fsi --define:LOCAL_BUILD PollutantPlume.fsx                 (defaults)
//   dotnet fsi --define:LOCAL_BUILD PollutantPlume.fsx -- --help       (show options)
//   dotnet fsi --define:LOCAL_BUILD PollutantPlume.fsx -- --velocity 0.02 --shots 400000
//   dotnet fsi --define:LOCAL_BUILD PollutantPlume.fsx -- --walls
//   dotnet fsi --define:LOCAL_BUILD PollutantPlume.fsx -- --reuse
//
// References:
//   [1] Budinski, "Quantum algorithm for the advection–diffusion equation simulated
//       with the lattice Boltzmann method", Quantum Inf. Process. 20, 57 (2021)
//   [2] Succi, Itani, Sreenivasan, Steijl, "Quantum computing for fluids: where do we
//       stand?", EPL 144, 10001 (2023)
//   [3] Krüger et al., "The Lattice Boltzmann Method", Springer (2017), ch. 8
// ==============================================================================

// The library comes from NuGet; `dotnet fsi --define:LOCAL_BUILD <script>` uses the repo's Debug build.
#if LOCAL_BUILD
#r "../../src/FSharp.Azure.Quantum/bin/Debug/net10.0/FSharp.Azure.Quantum.dll"
#else
#r "nuget: FSharp.Azure.Quantum"
#endif

#load "../_common/Cli.fs"

open System
open System.Threading
open FSharp.Azure.Quantum.Examples.Common
open FSharp.Azure.Quantum.Algorithms
open FSharp.Azure.Quantum.Business.FluidFlow
open FSharp.Azure.Quantum.Backends.LocalBackend

// ==============================================================================
// CLI ARGUMENT PARSING
// ==============================================================================

let argv = fsi.CommandLineArgs |> Array.skip 1
let args = Cli.parse argv

Cli.exitIfHelp
    "PollutantPlume.fsx"
    "Quantum lattice Boltzmann simulation of a drifting, spreading pollutant plume."
    [
        {
            Cli.OptionSpec.Name = "velocity"
            Description = "Flow speed along the channel (m/s)"
            Default = Some "0.01"
        }
        {
            Cli.OptionSpec.Name = "diffusivity"
            Description = "Diffusivity (m²/s)"
            Default = Some "0.0025"
        }
        {
            Cli.OptionSpec.Name = "duration"
            Description = "Simulated time (s)"
            Default = Some "4"
        }
        {
            Cli.OptionSpec.Name = "shots"
            Description = "Shots on the local simulator"
            Default = Some "200000"
        }
        {
            Cli.OptionSpec.Name = "reuse"
            Description = "Reuse collision ancillas with mid-circuit resets (simulated trajectory by trajectory)"
            Default = None
        }
        {
            Cli.OptionSpec.Name = "walls"
            Description = "Channel walls across the flow (no-flux) instead of a periodic side"
            Default = None
        }
    ]
    args

let speed = Cli.getFloatOr "velocity" 0.01 args
let diffusivityValue = Cli.getFloatOr "diffusivity" 0.0025 args
let durationValue = Cli.getFloatOr "duration" 4.0 args
let shotCount = Cli.getIntOr "shots" 200_000 args

let reuse = Cli.hasFlag "reuse" args

let sideBoundary =
    if Cli.hasFlag "walls" args then
        QuantumLatticeBoltzmann.NoFlux
    else
        QuantumLatticeBoltzmann.Periodic

let fail (message: string) =
    eprintfn "%s" message
    exit 1

// ==============================================================================
// THE PROBLEM, IN PHYSICAL UNITS
// ==============================================================================

// A 1.6 m × 0.8 m channel in 0.1 m cells; the plume starts 0.4 m downstream.
let problem =
    fluidFlow {
        domain [ 1.6; 0.8 ]
        cells [ 16; 8 ]
        boundaries [ QuantumLatticeBoltzmann.Periodic; sideBoundary ]
        diffusivity diffusivityValue
        velocity [ speed; 0.0 ]
        duration durationValue
        release (GaussianPlume([| 0.4; 0.4 |], [| 0.1; 0.1 |], 1.0))
        shots shotCount
        ancillaReuse reuse
        backend (LocalBackend())
    }
    |> function
        | Ok p -> p
        | Error e -> fail e.Message

let estimateOf p =
    match estimate p with
    | Ok e -> e
    | Error e -> fail e.Message

let sizing = estimateOf problem

printfn "Lattice:  %A, Δx = %g m, Δt = %g s, %d steps, ω = %.4f, cell Péclet %.2f"
    problem.LatticeProblem.Lattice problem.CellSize problem.TimeStep problem.LatticeProblem.Steps
    problem.LatticeProblem.Relaxation problem.CellPeclet

printfn "Circuit:  %d qubits (%d position, %d velocity, %d ancilla, %d counter), %d gates, %d resets"
    sizing.Resources.Qubits sizing.Resources.PositionQubits sizing.Resources.VelocityQubits
    sizing.Resources.AncillaQubits sizing.Resources.CounterQubits sizing.Resources.Gates sizing.Resources.Resets

// ==============================================================================
// RUN ON THE LOCAL SIMULATOR AND COMPARE
// ==============================================================================

let reference =
    match classicalReference problem with
    | Ok r -> r
    | Error e -> fail e.Message

let solution =
    match (solveAsync problem CancellationToken.None).Result with
    | Ok s -> s
    | Error e -> fail e.Message

printfn "Shots:    %d kept of %d (post-selection %.3f, %d trajectories)"
    solution.Run.KeptShots solution.Run.Shots solution.Run.SuccessProbability solution.Run.Trajectories

[<Literal>]
let shades = " .:-=+*#%@"

let render (values: int -> int -> float) =
    let peak = Seq.max (seq { for y in 0..7 do for x in 0..15 -> values x y })

    [ for y in 7 .. -1 .. 0 ->
          String(
              Array.init 16 (fun x ->
                  let level = int (values x y / peak * float (shades.Length - 1) + 0.5)
                  shades[max 0 (min (shades.Length - 1) level)])
          ) ]

let quantumRows =
    render (fun x y -> QuantumLatticeBoltzmann.densityAt [| x; y |] solution.Field)

let classicalRows = render (fun x y -> reference[x + 16 * y])

printfn ""
printfn "  quantum            classical"

for q, c in List.zip quantumRows classicalRows do
    printfn "  %s   %s" q c

printfn ""
printfn "Relative L2 difference from the classical lattice dynamics: %.4f" (relativeError reference solution)

// Analytic plume: the centre drifts by u·T and the variance grows by 2·D·T.
let expectedCentre = 0.4 + speed * durationValue
let expectedSpread = sqrt (0.1 * 0.1 + 2.0 * diffusivityValue * durationValue)

printfn "Centre along the flow: %.3f m (analytic %.3f m)" solution.Centroid[0] expectedCentre
printfn "Spread along the flow: %.3f m (analytic %.3f m)" solution.Spread[0] expectedSpread
printfn "Amount in the domain:  %.5f (conserved)" solution.Amount

// ==============================================================================
// SIZING FOR CLOUD HARDWARE
// ==============================================================================

// Half a second of the same flow on finer grids. Position qubits grow with log2 of the cells and
// the steps as 1/Δx². Fresh ancillas add a qubit or two per step; reused ones (mid-circuit
// reset: Rigetti, Quantinuum, Atom Computing or IQM) add only a log2(steps) failure counter. Pass a
// cloud backend to `backend` and `estimate` names any target too small.
printfn ""
printfn "Finer grids, 0.5 s (estimate only):"
printfn "  %-11s %6s %9s %9s %13s" "cells" "steps" "fresh" "reused" "gates (fresh)"

for n in [ 32; 128; 512 ] do
    let fine =
        fluidFlow {
            domain [ 1.6; 0.8 ]
            cells [ 2 * n; n ]
            diffusivity diffusivityValue
            velocity [ speed; 0.0 ]
            duration 0.5
            release (PointRelease([| 0.4; 0.4 |], 1.0))
        }

    match fine |> Result.bind estimate with
    | Ok e ->
        printfn "  %-11s %6d %9d %9d %13d" $"{2 * n}×{n}" e.TimeSteps e.QubitsWithoutReuse e.QubitsWithReuse e.Resources.Gates
    | Error e -> printfn "  %d×%d: %s" (2 * n) n e.Message
