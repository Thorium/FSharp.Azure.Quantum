namespace FSharp.Azure.Quantum.Tests

open System.Threading
open System.Threading.Tasks
open Xunit
open FSharp.Azure.Quantum
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Algorithms
open FSharp.Azure.Quantum.Business
open FSharp.Azure.Quantum.Business.FluidFlow
open FSharp.Azure.Quantum.Backends

/// The fluid-flow builder: physical units to lattice units, stability limits stated in physical
/// terms, and a run against the classical reference. Every simulated circuit is at most 14 qubits.
module FluidFlowBuilderTests =

    /// 2D plume on an 8 × 8 grid of 0.1 m cells: c_s² = 1/2, so 4 s at D = 0.0025 m²/s is
    /// 4 steps, at ω just below 1 because the flow takes its u² out of what diffuses.
    let private plume (backendChoice: BackendAbstraction.IQuantumBackend option) =
        let config =
            fluidFlow {
                domain [ 0.8; 0.8 ]
                cells [ 8; 8 ]
                diffusivity 0.0025
                velocity [ 0.004; 0.0 ]
                duration 4.0
                release (GaussianPlume([| 0.3; 0.4 |], [| 0.1; 0.1 |], 1.0))
                shots 200_000
            }

        match backendChoice with
        | Some b -> config |> Result.map (fun p -> { p with Backend = ValueSome b })
        | None -> config

    let private refusedOn (field: string) (result: QuantumResult<FlowProblem>) =
        match result with
        | Ok _ -> failwith $"expected a refusal on {field}"
        | Error(QuantumError.ValidationError(f, reason)) ->
            Assert.Equal(field, f)
            reason
        | Error e -> failwith e.Message

    [<Fact>]
    let ``The default time step is the largest number of steps that keeps ω at most 1`` () =
        match plume None with
        | Error e -> Assert.Fail(e.Message)
        | Ok p ->
            Assert.Equal(4, p.LatticeProblem.Steps)
            Assert.InRange(p.LatticeProblem.Relaxation, 0.999, 1.0)
            // D·Δt/Δx² in lattice units, whatever the flow.
            Assert.Equal(0.25, QuantumLatticeBoltzmann.diffusivity p.LatticeProblem, 12)
            Assert.Equal(QuantumLatticeBoltzmann.D2Q4, p.LatticeProblem.Lattice)
            Assert.Equal(0.1, p.CellSize, 12)
            Assert.Equal(1.0, p.TimeStep, 12)
            Assert.Equal(0.04, p.LatticeProblem.Velocity[0], 12)
            Assert.Equal(0.16, p.CellPeclet, 12)

    [<Fact>]
    let ``A flow too fast for the lattice is refused with the cell size that would do`` () =
        // D1Q3 keeps its rest population non-negative up to |u| = √(2/3) cells per step: a cell
        // Péclet number of 6·√(2/3) ≈ 4.9, so Δx ≤ 4.9·D/|u| = 0.049 m. Here it is 12.5.
        let reason =
            fluidFlow {
                domain [ 1.0 ]
                cells [ 8 ]
                lattice QuantumLatticeBoltzmann.D1Q3
                diffusivity 0.001
                velocity [ 0.1 ]
                duration 10.0
                release (PointRelease([| 0.5 |], 1.0))
            }
            |> refusedOn "Velocity"

        Assert.Contains("Péclet", reason)
        Assert.Contains("0.049 m", reason)

    [<Fact>]
    let ``A duration too short for a whole number of steps to carry the flow is refused as such`` () =
        // One stable step fits 0.5 s and would move the flow a whole cell: nothing left to diffuse.
        let reason =
            fluidFlow {
                domain [ 8.0 ]
                cells [ 8 ]
                diffusivity 1.0
                velocity [ 2.0 ]
                duration 0.5
                release (PointRelease([| 4.0 |], 1.0))
            }
            |> refusedOn "Duration"

        Assert.Contains("longer duration", reason)

    [<Fact>]
    let ``A point release outside the domain is refused`` () =
        let reason =
            fluidFlow {
                domain [ 1.0 ]
                cells [ 16 ]
                diffusivity 0.001
                duration 10.0
                release (PointRelease([| 5.0 |], 1.0))
            }
            |> refusedOn "Release"

        Assert.Contains("outside the domain", reason)

    [<Fact>]
    let ``The spread along the flow is the stated diffusivity at any flow speed`` () =
        // Cell Péclet number 1.5: the reference lattice dynamics must still give variance 2·D·T.
        let problem =
            fluidFlow {
                domain [ 25.6 ]
                cells [ 256 ]
                diffusivity 0.01
                velocity [ 0.15 ]
                duration 30.0
                release (PointRelease([| 6.45 |], 1.0))
            }

        match problem |> Result.bind (fun p -> classicalReference p |> Result.map (fun r -> p, r)) with
        | Error e -> Assert.Fail(e.Message)
        | Ok(p, reference) ->
            let total = Array.sum reference
            let position x = (float x + 0.5) * p.CellSize
            let mean = (reference |> Array.mapi (fun x c -> position x * c) |> Array.sum) / total

            let variance =
                (reference |> Array.mapi (fun x c -> (position x - mean) ** 2.0 * c) |> Array.sum) / total

            Assert.Equal(6.45 + 0.15 * 30.0, mean, 6)
            Assert.InRange(variance / (2.0 * 0.01 * 30.0), 0.98, 1.02)

    [<Fact>]
    let ``From C# a null velocity is a fluid at rest`` () =
        let problem =
            CSharpBuilders.FluidFlowProblem(
                [| 1.0 |],
                [| 16 |],
                0.001,
                null,
                10.0,
                PointRelease([| 0.5 |], 1.0),
                LocalBackend.LocalBackend()
            )

        match problem with
        | Error e -> Assert.Fail(e.Message)
        | Ok p -> Assert.Equal<float[]>([| 0.0 |], p.LatticeProblem.Velocity)

    [<Fact>]
    let ``More steps than keep the populations non-negative are refused`` () =
        let reason =
            fluidFlow {
                domain [ 0.8; 0.8 ]
                cells [ 8; 8 ]
                diffusivity 0.0025
                duration 4.0
                timeSteps 5
                release (PointRelease([| 0.4; 0.4 |], 1.0))
            }
            |> refusedOn "TimeSteps"

        Assert.Contains("at most 4 steps", reason)

    [<Fact>]
    let ``Cells must be square and powers of 2`` () =
        fluidFlow {
            domain [ 1.0; 0.5 ]
            cells [ 8; 8 ]
            diffusivity 0.01
            duration 1.0
            release (PointRelease([| 0.5; 0.25 |], 1.0))
        }
        |> refusedOn "Cells"
        |> ignore

        fluidFlow {
            domain [ 1.0 ]
            cells [ 6 ]
            diffusivity 0.01
            duration 1.0
            release (PointRelease([| 0.5 |], 1.0))
        }
        |> refusedOn "Cells"
        |> ignore

    [<Fact>]
    let ``Walls along an axis with flow along it are refused`` () =
        fluidFlow {
            domain [ 0.8 ]
            cells [ 8 ]
            boundaries [ QuantumLatticeBoltzmann.NoFlux ]
            diffusivity 0.005
            velocity [ 0.001 ]
            duration 2.0
            release (PointRelease([| 0.4 |], 1.0))
        }
        |> refusedOn "Boundaries"
        |> ignore

    [<Fact>]
    let ``Estimate sizes the circuit and names a backend too small for it`` () =
        match plume (Some(CapacityStubBackend("stub-8", Some 8))) |> Result.bind estimate with
        | Error e -> Assert.Fail(e.Message)
        | Ok e ->
            // 6 position + 2 velocity + 3 collisions × 2 ancillas (ω < 1 with flow).
            Assert.Equal(14, e.Resources.Qubits)
            Assert.Equal(4, e.TimeSteps)
            Assert.Contains("runs at most 8", e.BackendLimit |> Option.defaultValue "")

    [<Fact>]
    let ``Solving without a backend is an error, not a classical answer`` () : Task =
        task {
            match plume None with
            | Error e -> Assert.Fail(e.Message)
            | Ok p ->
                let! result = solveAsync p CancellationToken.None
                Assert.True(Result.isError result)
        }

    [<Fact>]
    let ``A plume run on the local simulator matches the classical lattice dynamics`` () : Task =
        task {
            match plume (Some(LocalBackend.LocalBackend())) with
            | Error e -> Assert.Fail(e.Message)
            | Ok p ->
                let reference =
                    match classicalReference p with
                    | Ok r -> r
                    | Error e -> failwith e.Message

                let! result = solveAsync p CancellationToken.None

                match result with
                | Error e -> Assert.Fail(e.Message)
                | Ok s ->
                    let error = relativeError reference s
                    Assert.True(error < 0.03, $"relative L2 error {error}")
                    // Mass is conserved exactly by the readout's normalisation.
                    Assert.Equal(reference |> Array.sum |> (*) 0.01, s.Amount, 9)
                    // The plume drifts with the flow: 0.004 m/s for 4 s from x = 0.3 m.
                    Assert.True(abs (s.Centroid[0] - 0.316) < 0.01, $"centroid {s.Centroid[0]}")
                    Assert.True(abs (s.Centroid[1] - 0.4) < 0.01, $"centroid {s.Centroid[1]}")
        }

    [<Fact>]
    let ``A point release keeps its amount`` () : Task =
        task {
            let problem =
                fluidFlow {
                    domain [ 0.8 ]
                    cells [ 8 ]
                    boundaries [ QuantumLatticeBoltzmann.NoFlux ]
                    diffusivity 0.005
                    duration 4.0
                    release (PointRelease([| 0.25 |], 3.0))
                    shots 20_000
                    backend (LocalBackend.LocalBackend())
                }

            match problem with
            | Error e -> Assert.Fail(e.Message)
            | Ok p ->
                let! result = solveAsync p CancellationToken.None

                match result with
                | Error e -> Assert.Fail(e.Message)
                | Ok s ->
                    Assert.Equal(3.0, s.Amount, 9)
                    Assert.Equal(3.0, amountIn [| 0.0 |] [| 0.8 |] s, 9)
        }

    [<Fact>]
    let ``Estimate gives the width with and without ancilla reuse`` () =
        let problem =
            fluidFlow {
                domain [ 1.0 ]
                cells [ 64 ]
                diffusivity 0.005
                duration 6.25
                release (PointRelease([| 0.5 |], 1.0))
                ancillaReuse true
            }

        match problem |> Result.bind estimate with
        | Error e -> Assert.Fail(e.Message)
        | Ok e ->
            // Δx = 1/64 m, c_s² = 1: 2·D·T/(c_s²·Δx²) = 256 steps at exactly ω = 1, so one
            // ancilla per collision; 255 failures need an 8-qubit counter.
            Assert.Equal(256, e.TimeSteps)
            Assert.Equal(6 + 1 + 255, e.QubitsWithoutReuse)
            Assert.Equal(6 + 1 + 1 + 8, e.QubitsWithReuse)
            Assert.Equal(e.QubitsWithReuse, e.Resources.Qubits)
