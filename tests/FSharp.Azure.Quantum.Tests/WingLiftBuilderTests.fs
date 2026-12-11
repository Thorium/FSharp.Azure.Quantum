namespace FSharp.Azure.Quantum.Tests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open FSharp.Azure.Quantum
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Algorithms.HHLTypes
open FSharp.Azure.Quantum.Business
open FSharp.Azure.Quantum.Business.WingLift
open FSharp.Azure.Quantum.Backends

/// The wing-lift builder: the panel equations against thin-airfoil theory, HHL against the
/// classical solution of the same equations on both execution routes, and validation. Every
/// simulated circuit is at most 9 qubits.
module WingLiftBuilderTests =

    let private ok =
        function
        | Ok v -> v
        | Error(e: QuantumError) -> failwith e.Message

    let private refusedOn (field: string) (result: QuantumResult<LiftProblem>) =
        match result with
        | Ok _ -> failwith $"expected a refusal on {field}"
        | Error(QuantumError.ValidationError(f, reason)) ->
            Assert.Equal(field, f)
            reason
        | Error e -> failwith e.Message

    /// A light aircraft wing: NACA 2412, 1.5 m chord, 10 m span, 60 m/s at sea level.
    let private wing (section: Airfoil) (degrees: float) (panelCount: int) (register: int) =
        wingLift {
            airfoil section
            chord 1.5
            span 10.0
            angleOfAttack degrees
            airspeed 60.0
            panels panelCount
            eigenvalueQubits register
            backend (LocalBackend.LocalBackend())
        }

    [<Theory>]
    [<InlineData(2)>]
    [<InlineData(4)>]
    [<InlineData(16)>]
    let ``A flat plate lifts with slope 2π about its quarter chord at any panel count`` (panelCount: int) =
        let loads = wing FlatPlate 5.0 panelCount 6 |> ok |> classicalReference |> ok
        Assert.Equal(2.0 * Math.PI * 5.0 * Math.PI / 180.0, loads.SectionLiftCoefficient, 10)
        Assert.Equal(0.0, loads.MomentCoefficient, 10)
        Assert.Equal(0.25, loads.CentreOfPressure.Value, 10)

    [<Fact>]
    let ``NACA 2412 has the zero-lift angle and moment of thin-airfoil theory`` () =
        // Thin-airfoil theory for the 2412 camber line: zero-lift angle −2.077°, c_m about the
        // quarter chord −0.0532.
        let loads = wing (Naca4 "2412") 4.0 32 6 |> ok |> classicalReference |> ok
        Assert.Equal(2.0 * Math.PI * (4.0 + 2.077) * Math.PI / 180.0, loads.SectionLiftCoefficient, 3)
        Assert.Equal(-0.0532, loads.MomentCoefficient, 3)

    [<Fact>]
    let ``A finite wing loses lift by the lifting-line factor and gains induced drag`` () =
        let loads = wing (Naca4 "2412") 4.0 4 6 |> ok |> classicalReference |> ok
        let finite = loads.Wing.Value
        let aspectRatio = 10.0 / 1.5
        let dynamicPressure = 0.5 * 1.225 * 60.0 * 60.0
        Assert.Equal(aspectRatio, finite.AspectRatio, 12)
        Assert.Equal(loads.SectionLiftCoefficient / (1.0 + 2.0 / aspectRatio), finite.LiftCoefficient, 12)
        Assert.Equal(dynamicPressure * 15.0 * finite.LiftCoefficient, finite.Lift, 6)
        Assert.Equal(finite.LiftCoefficient ** 2.0 / (Math.PI * aspectRatio), finite.InducedDragCoefficient, 12)
        Assert.Equal(dynamicPressure * 1.5 * loads.SectionLiftCoefficient, loads.LiftPerSpan, 6)

    [<Fact>]
    let ``HHL on the local simulator gives the lift of the classical panel solution`` () =
        let problem = wing (Naca4 "2412") 4.0 4 5 |> ok
        let reference = classicalReference problem |> ok
        let solution = solve problem |> ok
        Assert.Equal(8, solution.Qubits)
        Assert.Equal(HhlReadout.Amplitudes, solution.Readout)
        Assert.Equal(0, solution.Circuits)
        Assert.InRange(solution.Loads.Wing.Value.Lift / reference.Wing.Value.Lift, 0.99, 1.01)
        Assert.InRange(solution.Loads.MomentCoefficient, reference.MomentCoefficient - 0.005, reference.MomentCoefficient + 0.005)
        Assert.InRange(solution.Residual, 0.0, 0.05)

    [<Fact>]
    let ``More eigenvalue qubits lower the residual of the panel equations`` () =
        let residual register = (wing (Naca4 "2412") 4.0 4 register |> ok |> solve |> ok).Residual
        Assert.True(residual 6 < residual 4, "6 eigenvalue qubits must beat 4")

    [<Fact>]
    let ``A backend that runs whole circuits measures the lift with its signs`` () =
        // Negative angle of attack on a cambered section: the vortex strengths change sign along
        // the chord, so the lift is right only if the interference circuits recover the signs.
        let sampled =
            { (wing (Naca4 "4412") -3.0 4 5 |> ok) with
                Backend = ValueSome(QlbmBackends.SamplingBackend(400_000, 11) :> BackendAbstraction.IQuantumBackend)
            }

        let reference = classicalReference sampled |> ok
        Assert.Contains(reference.Circulation, fun g -> g < 0.0)
        Assert.Contains(reference.Circulation, fun g -> g > 0.0)
        let solution = solve sampled |> ok
        Assert.Equal(HhlReadout.MeasuredRelativePhases, solution.Readout)
        // One circuit for the magnitudes and one per solution qubit for the signs.
        Assert.Equal(3, solution.Circuits)
        Assert.InRange(solution.Loads.SectionLiftCoefficient, reference.SectionLiftCoefficient - 0.01, reference.SectionLiftCoefficient + 0.01)

    [<Fact>]
    let ``Estimate sizes the circuit and names a backend too small for it`` () =
        let problem =
            { (wing (Naca4 "2412") 4.0 8 6 |> ok) with
                Backend = ValueSome(CapacityStubBackend("stub-8", Some 8) :> BackendAbstraction.IQuantumBackend)
            }

        let sized = estimate problem |> ok
        // 6 eigenvalue + 3 solution + 1 ancilla.
        Assert.Equal(10, sized.Qubits)
        Assert.Equal(4, sized.CircuitsOnHardware)
        Assert.InRange(sized.ConditionNumber, 2.0, 3.0)
        Assert.True(sized.Gates > 1000)
        Assert.Contains("runs at most 8", sized.BackendLimit |> Option.defaultValue "")

        match solve problem with
        | Ok _ -> Assert.Fail "a 10-qubit circuit must be refused on an 8-qubit backend"
        | Error e -> Assert.Contains("8", e.Message)

    [<Fact>]
    let ``Solving without a backend is an error, not a classical answer`` () =
        let problem =
            wingLift {
                airfoil FlatPlate
                chord 1.0
                angleOfAttack 3.0
                airspeed 50.0
            }
            |> ok

        Assert.True(Result.isError (solve problem))
        Assert.True(problem.Span.IsNone)
        Assert.True((classicalReference problem |> ok).Wing.IsNone)

    [<Fact>]
    let ``Flow outside the model is refused in physical terms`` () =
        let basic = wing (Naca4 "2412") 4.0 4 6 |> ok

        let config degrees speed section panelCount : LiftConfig =
            {
                Airfoil = section
                Chord = basic.Chord
                Span = basic.Span
                AngleOfAttack = degrees
                Airspeed = speed
                AirDensity = 1.225
                SpeedOfSound = 340.3
                Panels = panelCount
                EigenvalueQubits = 6
                Backend = ValueNone
            }

        Assert.Contains("stall", problemOf (config 20.0 60.0 (Some(Naca4 "2412")) 4) |> refusedOn "AngleOfAttack")
        Assert.Contains("Mach 0.73", problemOf (config 4.0 250.0 (Some(Naca4 "2412")) 4) |> refusedOn "Airspeed")
        Assert.Contains("power of 2", problemOf (config 4.0 60.0 (Some(Naca4 "2412")) 6) |> refusedOn "Panels")
        Assert.Contains("four digits", problemOf (config 4.0 60.0 (Some(Naca4 "23012")) 4) |> refusedOn "Airfoil")
        Assert.Contains("camber position", problemOf (config 4.0 60.0 (Some(Naca4 "2012")) 4) |> refusedOn "Airfoil")
        problemOf (config 4.0 60.0 None 4) |> refusedOn "Airfoil" |> ignore
        Assert.Contains("lift is zero", problemOf (config 0.0 60.0 (Some FlatPlate) 4) |> refusedOn "AngleOfAttack")

    [<Fact>]
    let ``A camber slope function gives the same loads as the NACA section it describes`` () =
        let slope x =
            if x < 0.4 then 2.0 * 0.02 / 0.16 * (0.4 - x) else 2.0 * 0.02 / 0.36 * (0.4 - x)

        let named = wing (Naca4 "2412") 4.0 8 6 |> ok |> classicalReference |> ok
        let custom = wing (CamberSlope slope) 4.0 8 6 |> ok |> classicalReference |> ok
        Assert.Equal(named.SectionLiftCoefficient, custom.SectionLiftCoefficient, 12)

    [<Fact>]
    let ``solveAsync honours a cancelled token`` () : Task =
        task {
            use cancelled = new CancellationTokenSource()
            cancelled.Cancel()
            let problem = wing (Naca4 "2412") 4.0 4 5 |> ok

            let! _ =
                Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> solveAsync problem cancelled.Token :> Task)

            ()
        }
