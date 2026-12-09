using System;
using FSharp.Azure.Quantum.Business;

namespace CSharpConsumer
{
    class Program
    {
        static async Task Main(string[] args)
        {
            Console.WriteLine("C# Consumer for Quantum DSLs");

            // 1. Quantum Risk Engine
            Console.WriteLine("\n--- Testing QuantumRiskEngine ---");

            var report = await new FSharp.Azure.Quantum.Business.CSharp.QuantumRiskEngineBuilder()
                .SetConfidenceLevel(0.99)
                .WithMarketReturns(new[] { 0.012, -0.031, 0.004, -0.008, 0.021, -0.015, 0.007, -0.002, 0.016, -0.024 })
                .CalculateMetric(RiskMetric.ValueAtRisk)
                .BuildAndRunAsync();

            Console.WriteLine($"Confidence Level: {report.ConfidenceLevel}");
            Console.WriteLine($"Method: {report.Method}");
            Console.WriteLine($"VaR Calculated: {report.VaR.IsSome}");

            // 2. Quantum Drug Discovery
            Console.WriteLine("\n--- Testing QuantumDrugDiscovery ---");
            
            var drugResult = await new FSharp.Azure.Quantum.Business.CSharp.QuantumDrugDiscoveryBuilder()
                .TargetProteinFromPdb("test.pdb")
                .UseMethod(ScreeningMethod.QuantumKernelSVM)
                .RunAsync();

            if (drugResult.IsError)
            {
                // Expected error
                var error = drugResult.ErrorValue;
                Console.WriteLine($"Expected Validation Error: {error}");
            }
            else
            {
                Console.WriteLine("Unexpected Success (files don't exist?)");
            }

            // 3. Fluid flow (quantum lattice Boltzmann)
            Console.WriteLine("\n--- Testing FluidFlow ---");

            var problem = FSharp.Azure.Quantum.CSharpBuilders.FluidFlowProblem(
                domain: new[] { 0.8, 0.8 },
                cells: new[] { 8, 8 },
                diffusivity: 0.0025,
                velocity: new[] { 0.004, 0.0 },
                duration: 4.0,
                release: FluidFlow.Release.NewGaussianPlume(new[] { 0.3, 0.4 }, new[] { 0.1, 0.1 }, 1.0),
                backend: new FSharp.Azure.Quantum.Backends.LocalBackend.LocalBackend(),
                shots: 50_000);

            if (problem.IsError)
            {
                Console.WriteLine($"Problem refused: {problem.ErrorValue}");
            }
            else
            {
                var flow = await FSharp.Azure.Quantum.CSharpBuilders.SolveFluidFlowAsync(problem.ResultValue);

                if (flow.IsOk)
                {
                    var solution = flow.ResultValue;
                    Console.WriteLine($"Centre: {solution.Centroid[0]:F3} m, {solution.Centroid[1]:F3} m");
                    Console.WriteLine($"Kept {solution.Run.KeptShots} of {solution.Run.Shots} shots on {solution.Run.Qubits} qubits");
                }
                else
                {
                    Console.WriteLine($"Run failed: {flow.ErrorValue}");
                }
            }
        }
    }
}
