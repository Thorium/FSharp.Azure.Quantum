---
layout: default
title: Wing Lift (Potential Flow by HHL)
---

# Wing Lift: Potential Flow by HHL

The `wingLift` builder computes the lift of a wing from its section, chord, span, angle of attack and airspeed. It forms the panel equations of thin-airfoil theory and solves them with the HHL linear-system algorithm on the backend you choose.

```fsharp
open FSharp.Azure.Quantum.Business.WingLift
open FSharp.Azure.Quantum.Backends.LocalBackend

let problem =
    wingLift {
        airfoil (Naca4 "2412")
        chord 1.5                   // m
        span 10.0                   // m
        angleOfAttack 4.0           // degrees
        airspeed 60.0               // m/s
        backend (LocalBackend())
    }

match problem |> Result.bind solve with
| Ok s ->
    printfn "c_l = %.4f" s.Loads.SectionLiftCoefficient
    s.Loads.Wing |> ValueOption.iter (fun w -> printfn "lift %.0f N, induced drag %.0f N" w.Lift w.InducedDrag)
| Error e -> printfn "%s" e.Message
```

The builder returns the validated problem without running anything. `estimate` sizes the circuit, `solve` (or `solveAsync`) runs it, and `classicalReference` solves the same panel equations classically so you can check a quantum result.

## Builder operations

| Operation | Meaning |
|-----------|---------|
| `airfoil` | `FlatPlate`, `Naca4 "2412"` (any NACA four-digit code), or `CamberSlope f` with f the camber-line slope dz/dx at x/c |
| `chord` | Chord length (m) |
| `span` | Wing span (m); adds the finite-wing lift and induced drag |
| `angleOfAttack` | Angle of attack (degrees) |
| `airspeed` | Airspeed (m/s) |
| `airDensity` | Air density (kg/m³); 1.225 when not given |
| `speedOfSound` | Speed of sound (m/s); 340.3 when not given |
| `panels` | Panels along the chord, a power of 2; 4 when not given |
| `eigenvalueQubits` | Qubits of the HHL eigenvalue register; 6 when not given |
| `backend` | The backend `solve` runs on |

## Results

`LiftSolution.Loads` holds the section lift coefficient, the pitching moment about the quarter chord, the centre of pressure, the circulation of each panel and the lift per metre of span. With a span it also holds the wing's lift coefficient, lift and induced drag in newtons. `Residual` is ‖H·y − b‖/‖b‖ of the measured solution: how well it satisfies the panel equations. More eigenvalue qubits lower it.

## The model

- **Section**: thin-airfoil theory by the lumped-vortex panel method. The camber line is cut into N panels, each with a vortex at its quarter point, and no flow may cross the camber line at each panel's three-quarter point. The lift follows from the total circulation (Kutta–Joukowski): L′ = ρ·V·ΣΓ.
- **Wing**: Prandtl's lifting line with elliptical loading on a rectangular planform: C_L = c_l/(1 + 2/AR), and induced drag C_Di = C_L²/(π·AR).

## Limits

- Attached flow only: angles of attack up to 15°. Real sections stall, which potential flow does not model.
- Incompressible flow: up to Mach 0.3.
- Inviscid flow: no skin-friction or pressure drag, only induced drag.
- Thickness does not change the lift in thin-airfoil theory, so the last two digits of a NACA code are not used.
- This is the first estimate an engineer makes, not a replacement for a Navier–Stokes solver. A classical computer solves these panel equations in microseconds; the builder shows the quantum route end to end at a size today's simulators and hardware hold.

## How HHL solves it

- **The linear system**: listing the vortices from the trailing edge forward makes the panel matrix symmetric, H_ij = 1/(i + j − N + 3/2), so HHL takes it without a Hermitian embedding. The matrix depends on the panel count alone. The airfoil and the angle of attack enter through the right-hand side, so a lift curve is one matrix with many right-hand sides.
- **Conditioning**: the condition number is about 2 at 4 panels and 3 at 64, so a few eigenvalue qubits suffice. Each added eigenvalue qubit halves the bin width of phase estimation and roughly quadruples the gates.
- **Readout**: the lift needs the sum of the vortex strengths, so it needs their signs. A simulator reads the amplitudes; a backend that runs whole circuits only measures the magnitudes in one circuit and the signs in one interference circuit per solution qubit (`HHL.executeWithRelativePhases`).
- **Scale**: HHL gives the direction of the solution. Its length is the one that best satisfies the panel equations, which costs one matrix–vector product.

Measured on the local simulator for NACA 2412 at 4°, 4 panels (classical c_l 0.6685):

| Eigenvalue qubits | Total qubits | Gates | c_l | Residual |
|---|---|---|---|---|
| 4 | 7 | 4,644 | 0.6684 | 0.067 |
| 5 | 8 | 17,674 | 0.6687 | 0.030 |
| 6 | 9 | 70,482 | 0.6682 | 0.018 |
| 7 | 10 | 336,232 | 0.6685 | 0.008 |

## Sizing

```fsharp
match problem |> Result.bind estimate with
| Ok e ->
    printfn "%d qubits, %d gates, %d circuits on hardware" e.Qubits e.Gates e.CircuitsOnHardware
    e.BackendLimit |> Option.iter (printfn "Too wide: %s")
| Error e -> printfn "%s" e.Message
```

The qubit count is the eigenvalue register plus log₂ of the panel count plus one ancilla. The gate count grows with the panel count squared (the matrix has up to N(N + 1)/2 Pauli terms), which is why panels are capped at 64.

## Example

[examples/WingLift/LightAircraftWing.fsx](https://github.com/Thorium/FSharp.Azure.Quantum/blob/main/examples/WingLift/LightAircraftWing.fsx) computes the lift of a light aircraft wing, compares it with the classical solution and the aircraft's weight, draws the lift curve, and sizes finer panellings.
