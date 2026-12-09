---
layout: default
title: Fluid Flow (Quantum Lattice Boltzmann)
---

# Fluid Flow: Quantum Lattice Boltzmann

The `fluidFlow` builder simulates a scalar (heat, a pollutant, a dye) that spreads by diffusion and is carried by a uniform flow, in 1, 2 or 3 dimensions. You state the problem in physical units. The library picks the lattice, the time step and the relaxation rate, checks the stability limits, and runs a quantum lattice Boltzmann circuit on the backend you choose.

```fsharp
open System.Threading
open FSharp.Azure.Quantum.Algorithms
open FSharp.Azure.Quantum.Business.FluidFlow
open FSharp.Azure.Quantum.Backends.LocalBackend

let problem =
    fluidFlow {
        domain [ 1.6; 0.8 ]                 // m
        cells [ 16; 8 ]                     // powers of 2, square cells
        diffusivity 0.0025                  // m²/s
        velocity [ 0.01; 0.0 ]              // m/s
        duration 4.0                        // s
        release (GaussianPlume([| 0.4; 0.4 |], [| 0.1; 0.1 |], 1.0))
        shots 200_000
        backend (LocalBackend())
    }

task {
    match problem with
    | Error e -> printfn "%s" e.Message
    | Ok p ->
        let! solution = solveAsync p CancellationToken.None

        match solution with
        | Ok s -> printfn "centre %A m, spread %A m" s.Centroid s.Spread
        | Error e -> printfn "%s" e.Message
}
```

The builder returns the validated problem without running anything. `estimate` sizes the circuit, `solveAsync` runs it, and `classicalReference` computes the same lattice dynamics classically so you can check a quantum result.

## Builder operations

| Operation | Meaning |
|-----------|---------|
| `domain` | Length of the domain along each axis (m) |
| `cells` | Cells along each axis; each a power of 2, and all cells square |
| `boundaries` | `Periodic` (wraps around) or `NoFlux` (walls) per axis; periodic when not given |
| `diffusivity` | Diffusivity D (m²/s), positive |
| `velocity` | Uniform flow velocity (m/s); at rest when not given |
| `duration` | Simulated time (s) |
| `timeSteps` | Number of time steps; by default the most steps that keep ω ≤ 1 |
| `lattice` | `D1Q2`, `D1Q3`, `D2Q4`, `D2Q5`, `D3Q6` or `D3Q7`; `D1Q2`, `D2Q4` or `D3Q6` when not given |
| `release` | What is in the domain at time zero (below) |
| `shots` | Shots on a simulator; a cloud backend measures its own shot count |
| `ancillaReuse` | Reuse the collision ancillas with mid-circuit resets (below) |
| `backend` | The backend `solveAsync` runs on |

Releases, with positions and lengths in metres:

- `PointRelease(position, amount)`: the amount in the cell containing the position.
- `GaussianPlume(centre, width, peak)`: a Gaussian concentration.
- `Slab(lower, upper, concentration)`: a uniform concentration in a box.
- `Concentration f`: any function of position, sampled at cell centres.
- `CellValues values`: the concentration of every cell, index x₀ + N₀·(x₁ + N₁·x₂).

## Results

`FlowSolution` holds the concentration per cell (`Field`), the centre of mass and spread per axis in metres, the total amount, and the quantum run (`Run`: shots, kept shots, qubits, gates, backend, and whether the circuit went as one job). `concentrationAt`, `amountIn` and `relativeError` read the solution in physical terms.

## Limits

- Populations stay non-negative only when the relaxation rate ω is at most 1 and the flow is slow enough for the lattice. The second bounds the cell Péclet number |u|·Δx/D by a value that depends on the lattice and the flow direction: `D1Q2` and axis-aligned flow on `D2Q4` have no bound, `D1Q3` allows about 4.9, and a finer grid lowers the number. The builder states either limit in physical terms when a problem breaks it.
- The equilibrium carries the flow's u², so the drift is u and the diffusivity along each axis is the one you state at any flow speed. A flow oblique to the axes adds a cross-axis diffusion term proportional to u_a·u_b, which these axis-aligned lattices cannot cancel; align the flow with an axis where that matters.
- The flow velocity is uniform. A no-flux axis needs zero velocity along it.
- Diffusivity must be positive: the lattice always has some diffusion.
- The result comes from measured shots. A cell's concentration is read as √(count), so its relative error falls as 1/(2√count).

## How the circuit works

`QuantumLatticeBoltzmann` builds every gate from the lattice structure, never from a dense matrix:

- **Encoding**: the distribution functions f_i(x) are the amplitudes of one state over a position register (log₂ cells qubits per axis) and a velocity register (⌈log₂ q⌉ qubits).
- **Initial state**: the equilibrium of the initial concentration, a product of the direction weights on the velocity register and the concentration on the position register. A point release costs O(log N) gates; a smooth profile O(N) gates per axis.
- **Streaming**: a modular increment or decrement of an axis register, controlled by the velocity register, O(q·d·log N) multi-controlled X gates per step.
- **Collision**: the BGK operator (1 − ω)I + ω·|a⟩⟨1| is not unitary. It is block-encoded as a linear combination of unitaries with two ancillas per collision, or one at ω = 1: fresh ones for each collision, or one reused set and a failure counter. A shot counts when every ancilla (or the counter) reads 0.
- **Readout**: the velocity register is mapped so its |0⟩ amplitude is ρ(x)/√q. Post-selected counts give ρ ∝ √count, scaled by the conserved mass.
- **Walls**: a no-flux axis is simulated as a periodic axis of twice the length holding the mirrored field, one extra qubit.

The probability that a shot is kept is ‖ρ(T)‖² / (q·‖f(0)‖²·Πα²), where α is the collision normalisation. α is 1 for `D1Q2`, `D2Q4` and `D3Q6` at rest and close to 1 for slow flow, so on those lattices the kept fraction falls only as the field spreads out. `estimate` reports α and bounds on the kept fraction of each collision.

## Running on cloud hardware

Qubits grow with log₂ of the cell count, so a 1024 × 1024 grid needs 20 position qubits. The gate count grows with the number of time steps. The ancillas depend on the mode:

- **Fresh ancillas** (default): each collision has its own, so the width grows with the number of time steps.
- **Ancilla reuse** (`ancillaReuse true`): every collision uses the same one or two ancillas. After each collision a failure counter of ⌈log₂(failures + 1)⌉ qubits is incremented by the ancillas, which are then reset. A shot counts when the counter reads 0 at the end. The width grows with log₂ of the number of steps: 1024 × 512 cells with a flow, over 2048 steps, need 35 qubits instead of 4,115. For a handful of steps the counter can cost more than it saves.

Reuse needs mid-circuit reset. Rigetti receives Quil with `RESET`; Quantinuum, Atom Computing and IQM receive OpenQASM with `reset`. IonQ's circuit format has no reset, so a reuse circuit there is refused before any job is submitted. On a state-vector simulator a reset collapses one trajectory for every shot, so `solveAsync` runs whole trajectories until two pass every collision, samples the shots from the first, and estimates the pass probability as 1/(runs − 1) (`Run.Trajectories` is the run count).

Run `estimate` with a cloud backend set to see whether the target holds the circuit; it gives the width in both modes:

```fsharp
match problem |> Result.bind estimate with
| Ok e ->
    printfn "%d qubits, %d gates" e.Resources.Qubits e.Resources.Gates
    printfn "fresh ancillas: %d qubits, reused: %d qubits" e.QubitsWithoutReuse e.QubitsWithReuse
    e.BackendLimit |> Option.iter (printfn "Too wide: %s")
| Error e -> printfn "%s" e.Message
```

On a backend that runs whole circuits only (IonQ, Quantinuum, Rigetti, IQM, Atom Computing), `solveAsync` submits the circuit as one job and reads the result from the recorded counts, at any width the target runs.

## Lattice-level API

`QuantumLatticeBoltzmann.Problem` states the same problem in lattice units (cells per axis as qubits, ω, velocity in cells per step, steps). `circuit`, `estimate`, `runAsync` and `classicalReference` work on it directly; `FlowProblem.LatticeProblem` gives the lattice form of a builder problem.

## Example

[examples/FluidFlow/PollutantPlume.fsx](https://github.com/Thorium/FSharp.Azure.Quantum/blob/main/examples/FluidFlow/PollutantPlume.fsx) runs a drifting plume on the local simulator, compares it with the classical lattice dynamics and the analytic drift and spread, and sizes finer grids for cloud hardware.
