namespace FSharp.Azure.Quantum

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.FSharp.Collections
open FSharp.Azure.Quantum.Core.BackendAbstraction
open FSharp.Azure.Quantum.Core.CircuitAbstraction
open FSharp.Azure.Quantum.Core
open FSharp.Azure.Quantum.Business

/// <summary>
/// C#-friendly extensions for ALL builder APIs in FSharp.Azure.Quantum.
/// </summary>
///
/// <remarks>
/// **Design Philosophy:**
/// - F# remains the primary focus with idiomatic F# APIs
/// - C# overloads provide convenience without sacrificing F# ergonomics
/// - Use C# native types (IEnumerable, arrays) for better IDE support
/// - Extension methods keep the core F# API clean and maintainable
///
/// **Builders Covered:**
/// 1. GraphOptimizationBuilder - Graph coloring, TSP, MaxCut
///
/// **What This Module Provides:**
/// - Builder method overloads accepting IEnumerable&lt;T&gt; / T[] instead of F# list
/// - Extension methods for common conversions (Count, ToArray, etc.)
/// - C#-friendly helper methods for constructors
/// - Result&lt;T, E&gt; extension methods for C#-style error handling
/// </remarks>
[<Extension>]
module BuildersCSharpExtensions =

    // ============================================================================
    // GRAPH OPTIMIZATION BUILDER EXTENSIONS
    // ============================================================================

    /// <summary>Extension method for GraphOptimizationBuilder to accept IEnumerable&lt;Node&lt;T&gt;&gt;.</summary>
    [<Extension>]
    let NodesFromEnumerable
        (builder: GraphOptimization.GraphOptimizationBuilder<'TNode, 'TEdge>)
        (nodes: IEnumerable<GraphOptimization.Node<'TNode>>)
        =
        builder.Nodes(Seq.toList nodes)

    /// <summary>Extension method for GraphOptimizationBuilder to accept Node&lt;T&gt;[].</summary>
    [<Extension>]
    let NodesFromArray
        (builder: GraphOptimization.GraphOptimizationBuilder<'TNode, 'TEdge>)
        (nodes: GraphOptimization.Node<'TNode>[])
        =
        builder.Nodes(Array.toList nodes)

    /// <summary>Extension method for GraphOptimizationBuilder to accept IEnumerable&lt;Edge&lt;T&gt;&gt;.</summary>
    [<Extension>]
    let EdgesFromEnumerable
        (builder: GraphOptimization.GraphOptimizationBuilder<'TNode, 'TEdge>)
        (edges: IEnumerable<GraphOptimization.Edge<'TEdge>>)
        =
        builder.Edges(Seq.toList edges)

    /// <summary>Extension method for GraphOptimizationBuilder to accept Edge&lt;T&gt;[].</summary>
    [<Extension>]
    let EdgesFromArray
        (builder: GraphOptimization.GraphOptimizationBuilder<'TNode, 'TEdge>)
        (edges: GraphOptimization.Edge<'TEdge>[])
        =
        builder.Edges(Array.toList edges)

    // ============================================================================
    // COMMON LIST EXTENSIONS - Works for all F# lists
    // ============================================================================

    /// <summary>Convert F# list to IEnumerable&lt;T&gt; (already supported natively, included for completeness).</summary>
    [<Extension>]
    let ToEnumerable (fsharpList: 'T list) : IEnumerable<'T> = fsharpList :> IEnumerable<'T>

    /// <summary>Convert F# list to List&lt;T&gt; (C# List).</summary>
    [<Extension>]
    let ToCSharpList (fsharpList: 'T list) : ResizeArray<'T> = ResizeArray<'T>(fsharpList)

    /// <summary>Convert F# list to T[] array.</summary>
    [<Extension>]
    let ToArrayExt (fsharpList: 'T list) : 'T[] = List.toArray fsharpList

    /// <summary>Get count of F# list (C# helper - avoids ListModule.Length).</summary>
    [<Extension>]
    let Count (fsharpList: 'T list) : int = List.length fsharpList

    // ============================================================================
    // RESULT EXTENSIONS - C# Try Pattern
    // ============================================================================

    /// <summary>Try-pattern for Result&lt;T, string&gt; (C# helper).</summary>
    /// <remarks>Returns true if Ok, false if Error. Outputs the value or error message.</remarks>
    [<Extension>]
    let TryGetValue (result: Result<'T, string>) (value: byref<'T>) : bool =
        match result with
        | Ok v ->
            value <- v
            true
        | Error _ -> false

    /// <summary>Get error message from Result&lt;T, string&gt; (C# helper).</summary>
    [<Extension>]
    let GetErrorMessage (result: Result<'T, string>) : string =
        result |> Result.map (fun _ -> "") |> Result.defaultWith id

    /// <summary>Map Result&lt;T, E&gt; to Result&lt;U, E&gt; using C# Func&lt;T, U&gt;.</summary>
    [<Extension>]
    let MapResult (result: Result<'T, 'E>) (mapper: Func<'T, 'U>) : Result<'U, 'E> = Result.map mapper.Invoke result

    /// <summary>Bind Result&lt;T, E&gt; to Result&lt;U, E&gt; using C# Func&lt;T, Result&lt;U, E&gt;&gt;.</summary>
    [<Extension>]
    let BindResult (result: Result<'T, 'E>) (binder: Func<'T, Result<'U, 'E>>) : Result<'U, 'E> =
        Result.bind binder.Invoke result

    /// <summary>Check if Result is Ok (C# helper).</summary>
    [<Extension>]
    let IsOk (result: Result<'T, 'E>) : bool = result |> Result.isOk

    /// <summary>Check if Result is Error (C# helper).</summary>
    [<Extension>]
    let IsError (result: Result<'T, 'E>) : bool = result |> Result.isError

    /// <summary>Get Ok value from Result (throws if Error) (C# helper).</summary>
    /// <exception cref="InvalidOperationException">Thrown when result is Error</exception>
    [<Extension>]
    let GetOkValue (result: Result<'T, 'E>) : 'T =
        result
        |> Result.defaultWith (fun _ -> invalidOp "Cannot get Ok value from Error result")

    /// <summary>Get Error value from Result (throws if Ok) (C# helper).</summary>
    /// <exception cref="InvalidOperationException">Thrown when result is Ok</exception>
    [<Extension>]
    let GetErrorValue (result: Result<'T, 'E>) : 'E =
        result
        |> Result.map (fun _ -> invalidOp "Cannot get Error value from Ok result")
        |> Result.defaultWith id

    /// <summary>Get Ok value or default (C# helper).</summary>
    [<Extension>]
    let GetOkValueOrDefault (result: Result<'T, 'E>) (defaultValue: 'T) : 'T =
        result |> Result.defaultValue defaultValue

    // ============================================================================
    // TUPLE CONVERSIONS - C# Value Tuples <-> F# Tuples
    // ============================================================================

    /// <summary>Convert C# value tuple array to F# tuple list.</summary>
    let ValueTuplesToFSharpList (valueTuples: struct (string * float)[]) : (string * float) list =
        valueTuples |> Array.map (fun struct (a, b) -> (a, b)) |> Array.toList

    /// <summary>Convert F# tuple list to C# value tuple array.</summary>
    let FSharpListToValueTuples (fsharpTuples: (string * float) list) : struct (string * float)[] =
        fsharpTuples |> List.map (fun (a, b) -> struct (a, b)) |> List.toArray

// ============================================================================
// C# STATIC HELPER CLASS - Entry Point for C# Users
// ============================================================================

/// <summary>
/// Static class providing C#-idiomatic entry points for ALL builder APIs.
/// </summary>
///
/// <remarks>
/// Example usage (C#):
/// <code>
/// using static FSharp.Azure.Quantum.CSharpBuilders;
///
/// var item1 = Item("card_2", "2", ("weight", 2.0));
/// var item2 = Item("card_5", "5", ("weight", 5.0));
///
/// // Use KnapsackBuilder from Solvers/Classical/ instead
/// </code>
///
/// **Note:** Named `CSharpBuilders` (not `Builders`) to avoid namespace collision.
/// This allows C# code to use `using FSharp.Azure.Quantum.Builders;` for extension methods
/// without shadowing the conceptual "Builders" namespace.
/// </remarks>
[<AbstractClass; Sealed>]
type CSharpBuilders private () =

    // ============================================================================
    // GRAPH OPTIMIZATION
    // ============================================================================

    // TODO: GraphOptimizationBuilder.Create() is not accessible from this module context
    // C# users can use: GraphOptimization.GraphOptimizationBuilder<TNode, TEdge>.Create()

    /// <summary>Create a graph node.</summary>
    static member Node<'T when 'T: equality>(id: string, value: 'T) = GraphOptimization.node id value

    /// <summary>Create a graph node with properties.</summary>
    static member Node<'T when 'T: equality>
        (id: string, value: 'T, [<ParamArray>] properties: struct (string * obj)[])
        =
        let fsharpProps =
            properties |> Array.map (fun struct (k, v) -> (k, v)) |> Array.toList

        GraphOptimization.nodeWithProps id value fsharpProps

    /// <summary>Create an undirected edge.</summary>
    static member Edge(source: string, target: string, weight: float) =
        GraphOptimization.edge source target weight

    /// <summary>Create a directed edge.</summary>
    static member DirectedEdge(source: string, target: string, weight: float) =
        GraphOptimization.directedEdge source target weight

    // ============================================================================
    // MAXCUT BUILDER EXTENSIONS
    // ============================================================================

    /// <summary>Create MaxCut problem from vertices and edges (C# helper).</summary>
    /// <param name="vertices">Array of vertex names</param>
    /// <param name="edges">Array of (source, target, weight) tuples</param>
    static member MaxCutProblem(vertices: string[], edges: struct (string * string * float)[]) =
        let edgeList =
            edges |> Array.map (fun struct (s, t, w) -> (s, t, w)) |> Array.toList

        MaxCut.createProblem (Array.toList vertices) edgeList

    /// <summary>Create complete graph for MaxCut (all vertices connected) (C# helper).</summary>
    /// <param name="vertices">Array of vertex names</param>
    /// <param name="weight">Weight for all edges</param>
    static member CompleteGraph(vertices: string[], weight: float) =
        MaxCut.completeGraph (Array.toList vertices) weight

    /// <summary>Create cycle graph for MaxCut (vertices connected in a ring) (C# helper).</summary>
    /// <param name="vertices">Array of vertex names in cycle order</param>
    /// <param name="weight">Weight for all edges</param>
    static member CycleGraph(vertices: string[], weight: float) =
        MaxCut.cycleGraph (Array.toList vertices) weight

    // ============================================================================
    // KNAPSACK BUILDER EXTENSIONS
    // ============================================================================

    /// <summary>Create knapsack problem from items and capacity (C# helper).</summary>
    /// <param name="items">Array of (id, weight, value) tuples</param>
    /// <param name="capacity">Maximum total weight allowed</param>
    static member KnapsackProblem(items: struct (string * float * float)[], capacity: float) =
        let itemList =
            items |> Array.map (fun struct (pid, w, v) -> (pid, w, v)) |> Array.toList

        Knapsack.createProblem itemList capacity

    /// <summary>Find all valid combinations that sum exactly to capacity (classical enumeration).</summary>
    /// <param name="problem">Knapsack problem</param>
    /// <returns>Tuple of (all combinations, union of all items, combination count)</returns>
    /// <remarks>Uses classical enumeration. For quantum execution, use the overload with backend parameter.</remarks>
    static member FindAllValidCombinations(problem: Knapsack.Problem) =
        Knapsack.findAllValidCombinationsClassical problem

    /// <summary>Find all valid combinations that sum exactly to capacity using quantum backend, without blocking the calling thread.</summary>
    /// <param name="problem">Knapsack problem</param>
    /// <param name="backend">Quantum backend for QAOA execution</param>
    /// <param name="cancellationToken">Token that cancels the QAOA runs</param>
    /// <returns>Task with Ok of (all combinations, union of all items, combination count), or the solver error</returns>
    /// <remarks>Uses repeated QAOA sampling to discover subset-sum solutions; a subset that is never sampled is missing from the result.</remarks>
    static member FindAllValidCombinationsAsync
        (
            problem: Knapsack.Problem,
            backend: BackendAbstraction.IQuantumBackend,
            [<Optional>] cancellationToken: CancellationToken
        ) =
        Knapsack.findAllValidCombinationsAsync problem (Some backend) cancellationToken

    /// <summary>Find all exact combinations that sum to capacity (classical enumeration).</summary>
    /// <param name="problem">Knapsack problem</param>
    /// <returns>List of all valid combinations</returns>
    /// <remarks>Uses classical enumeration. For quantum execution, use the overload with backend parameter.</remarks>
    static member FindAllExactCombinations(problem: Knapsack.Problem) =
        Knapsack.findAllExactCombinationsClassical problem

    /// <summary>Find all exact combinations that sum to capacity using quantum backend, without blocking the calling thread.</summary>
    /// <param name="problem">Knapsack problem</param>
    /// <param name="backend">Quantum backend for QAOA execution</param>
    /// <param name="cancellationToken">Token that cancels the QAOA runs</param>
    /// <returns>Task with Ok of all valid combinations, or the solver error</returns>
    /// <remarks>Uses repeated QAOA sampling to discover subset-sum solutions; a subset that is never sampled is missing from the result.</remarks>
    static member FindAllExactCombinationsAsync
        (
            problem: Knapsack.Problem,
            backend: BackendAbstraction.IQuantumBackend,
            [<Optional>] cancellationToken: CancellationToken
        ) =
        Knapsack.findAllExactCombinationsAsync problem (Some backend) cancellationToken

    /// <summary>Find union of all items across all exact combinations (classical enumeration).</summary>
    /// <param name="problem">Knapsack problem</param>
    /// <returns>List of all items that appear in at least one valid combination</returns>
    /// <remarks>Uses classical enumeration. For quantum execution, use the overload with backend parameter.</remarks>
    static member FindAllCapturedItems(problem: Knapsack.Problem) =
        Knapsack.findAllCapturedItemsClassical problem

    /// <summary>Find union of all items across all exact combinations using quantum backend, without blocking the calling thread.</summary>
    /// <param name="problem">Knapsack problem</param>
    /// <param name="backend">Quantum backend for QAOA execution</param>
    /// <param name="cancellationToken">Token that cancels the QAOA runs</param>
    /// <returns>Task with Ok of all items that appear in at least one valid combination, or the solver error</returns>
    /// <remarks>Uses repeated QAOA sampling to discover subset-sum solutions; a subset that is never sampled is missing from the result.</remarks>
    static member FindAllCapturedItemsAsync
        (
            problem: Knapsack.Problem,
            backend: BackendAbstraction.IQuantumBackend,
            [<Optional>] cancellationToken: CancellationToken
        ) =
        Knapsack.findAllCapturedItemsAsync problem (Some backend) cancellationToken

    // ============================================================================
    // TSP BUILDER EXTENSIONS
    // ============================================================================

    /// <summary>Create TSP problem from cities with coordinates (C# helper).</summary>
    /// <param name="cities">Array of (name, x, y) tuples</param>
    static member TspProblem(cities: struct (string * float * float)[]) =
        let cityList =
            cities |> Array.map (fun struct (name, x, y) -> (name, x, y)) |> Array.toList

        TSP.createProblem cityList

    // ============================================================================
    // PORTFOLIO BUILDER EXTENSIONS
    // ============================================================================

    /// <summary>Create portfolio problem from assets and budget (C# helper).</summary>
    /// <param name="assets">Array of (symbol, expectedReturn, risk, price) tuples</param>
    /// <param name="budget">Total budget available</param>
    static member PortfolioProblem(assets: struct (string * float * float * float)[], budget: float) =
        let assetList =
            assets |> Array.map (fun struct (s, r, k, p) -> (s, r, k, p)) |> Array.toList

        Portfolio.createProblem assetList budget

    /// <summary>Create portfolio problem with a covariance matrix of the asset returns (C# helper).</summary>
    /// <param name="assets">Array of (symbol, expectedReturn, risk, price) tuples</param>
    /// <param name="budget">Total budget available</param>
    /// <param name="covariance">Covariance matrix, rows and columns in asset order (validated when solved)</param>
    static member PortfolioProblem
        (assets: struct (string * float * float * float)[], budget: float, covariance: float[,])
        =
        let assetList =
            assets |> Array.map (fun struct (s, r, k, p) -> (s, r, k, p)) |> Array.toList

        Portfolio.createProblemWithCovariance assetList budget covariance

    // ============================================================================
    // OPTION PRICING BUILDER EXTENSIONS - Quantum Monte Carlo
    // ============================================================================

    /// <summary>Price European call option using quantum Monte Carlo (C# helper).</summary>
    /// <param name="spotPrice">Current price of underlying asset</param>
    /// <param name="strikePrice">Strike price of the option</param>
    /// <param name="riskFreeRate">Risk-free interest rate (annualized)</param>
    /// <param name="volatility">Volatility of underlying asset (annualized)</param>
    /// <param name="timeToExpiry">Time to expiry in years</param>
    /// <param name="numQubits">Qubits discretising the price distribution into 2^numQubits levels (2 to 10)</param>
    /// <param name="groverIterations">Amplitude-amplification iterations; more give higher precision (0 to 100)</param>
    /// <param name="shots">Measurement shots for the amplitude estimate (1 to 1,000,000)</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="cancellationToken">Cancels the pricing</param>
    /// <returns>Task with option price result</returns>
    /// <remarks>
    /// **RULE1 COMPLIANCE**: Backend is REQUIRED (not optional).
    ///
    /// Uses Quantum Monte Carlo (amplitude estimation). Asymptotically it needs O(1/ε)
    /// oracle queries where classical Monte Carlo needs O(1/ε²) samples: a quadratic
    /// advantage on fault-tolerant hardware, not a measured speedup of this library.
    /// </remarks>
    static member PriceEuropeanCallAsync
        (
            spotPrice: float,
            strikePrice: float,
            riskFreeRate: float,
            volatility: float,
            timeToExpiry: float,
            numQubits: int,
            groverIterations: int,
            shots: int,
            backend: IQuantumBackend,
            [<Optional>] cancellationToken: CancellationToken
        ) : Task<QuantumResult<OptionPricing.OptionPrice>> =
        OptionPricing.priceEuropeanCallAsync
            spotPrice
            strikePrice
            riskFreeRate
            volatility
            timeToExpiry
            numQubits
            groverIterations
            shots
            backend
            cancellationToken

    /// <summary>Price European put option using quantum Monte Carlo (C# helper).</summary>
    /// <param name="spotPrice">Current price of underlying asset</param>
    /// <param name="strikePrice">Strike price of the option</param>
    /// <param name="riskFreeRate">Risk-free interest rate (annualized)</param>
    /// <param name="volatility">Volatility of underlying asset (annualized)</param>
    /// <param name="timeToExpiry">Time to expiry in years</param>
    /// <param name="numQubits">Qubits discretising the price distribution into 2^numQubits levels (2 to 10)</param>
    /// <param name="groverIterations">Amplitude-amplification iterations; more give higher precision (0 to 100)</param>
    /// <param name="shots">Measurement shots for the amplitude estimate (1 to 1,000,000)</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="cancellationToken">Cancels the pricing</param>
    /// <returns>Task with option price result</returns>
    static member PriceEuropeanPutAsync
        (
            spotPrice: float,
            strikePrice: float,
            riskFreeRate: float,
            volatility: float,
            timeToExpiry: float,
            numQubits: int,
            groverIterations: int,
            shots: int,
            backend: IQuantumBackend,
            [<Optional>] cancellationToken: CancellationToken
        ) : Task<QuantumResult<OptionPricing.OptionPrice>> =
        OptionPricing.priceEuropeanPutAsync
            spotPrice
            strikePrice
            riskFreeRate
            volatility
            timeToExpiry
            numQubits
            groverIterations
            shots
            backend
            cancellationToken

    /// <summary>Price Asian call option using quantum Monte Carlo (C# helper).</summary>
    /// <param name="spotPrice">Current price of underlying asset</param>
    /// <param name="strikePrice">Strike price of the option</param>
    /// <param name="riskFreeRate">Risk-free interest rate (annualized)</param>
    /// <param name="volatility">Volatility of underlying asset (annualized)</param>
    /// <param name="timeToExpiry">Time to expiry in years</param>
    /// <param name="timeSteps">Number of time steps for averaging</param>
    /// <param name="numQubits">Qubits discretising the price distribution into 2^numQubits levels (2 to 10)</param>
    /// <param name="groverIterations">Amplitude-amplification iterations; more give higher precision (0 to 100)</param>
    /// <param name="shots">Measurement shots for the amplitude estimate (1 to 1,000,000)</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="cancellationToken">Cancels the pricing</param>
    /// <returns>Task with option price result</returns>
    static member PriceAsianCallAsync
        (
            spotPrice: float,
            strikePrice: float,
            riskFreeRate: float,
            volatility: float,
            timeToExpiry: float,
            timeSteps: int,
            numQubits: int,
            groverIterations: int,
            shots: int,
            backend: IQuantumBackend,
            [<Optional>] cancellationToken: CancellationToken
        ) : Task<QuantumResult<OptionPricing.OptionPrice>> =
        OptionPricing.priceAsianCallAsync
            spotPrice
            strikePrice
            riskFreeRate
            volatility
            timeToExpiry
            timeSteps
            numQubits
            groverIterations
            shots
            backend
            cancellationToken

    /// <summary>Price Asian put option using quantum Monte Carlo (C# helper).</summary>
    /// <param name="spotPrice">Current price of underlying asset</param>
    /// <param name="strikePrice">Strike price of the option</param>
    /// <param name="riskFreeRate">Risk-free interest rate (annualized)</param>
    /// <param name="volatility">Volatility of underlying asset (annualized)</param>
    /// <param name="timeToExpiry">Time to expiry in years</param>
    /// <param name="timeSteps">Number of time steps for averaging</param>
    /// <param name="numQubits">Qubits discretising the price distribution into 2^numQubits levels (2 to 10)</param>
    /// <param name="groverIterations">Amplitude-amplification iterations; more give higher precision (0 to 100)</param>
    /// <param name="shots">Measurement shots for the amplitude estimate (1 to 1,000,000)</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="cancellationToken">Cancels the pricing</param>
    /// <returns>Task with option price result</returns>
    static member PriceAsianPutAsync
        (
            spotPrice: float,
            strikePrice: float,
            riskFreeRate: float,
            volatility: float,
            timeToExpiry: float,
            timeSteps: int,
            numQubits: int,
            groverIterations: int,
            shots: int,
            backend: IQuantumBackend,
            [<Optional>] cancellationToken: CancellationToken
        ) : Task<QuantumResult<OptionPricing.OptionPrice>> =
        OptionPricing.priceAsianPutAsync
            spotPrice
            strikePrice
            riskFreeRate
            volatility
            timeToExpiry
            timeSteps
            numQubits
            groverIterations
            shots
            backend
            cancellationToken

    // ============================================================================
    // QUANTUM TREE SEARCH BUILDER EXTENSIONS
    // ============================================================================

    /// <summary>Create a simple quantum tree search problem with defaults (C# helper).</summary>
    /// <typeparam name="T">Game state type</typeparam>
    /// <param name="initialState">Starting game state</param>
    /// <param name="evaluator">Function to evaluate positions</param>
    /// <param name="moveGenerator">Function to generate legal moves</param>
    static member QuantumTreeSearch<'T>
        (initialState: 'T, evaluator: Func<'T, float>, moveGenerator: Func<'T, IEnumerable<'T>>)
        =
        QuantumTreeSearch.simple initialState evaluator.Invoke (fun state -> moveGenerator.Invoke(state) |> Seq.toList)

    /// <summary>Create a game AI tree search problem (C# helper).</summary>
    /// <typeparam name="T">Game board type</typeparam>
    /// <param name="board">Current board state</param>
    /// <param name="depth">Search depth</param>
    /// <param name="branching">Expected branching factor</param>
    /// <param name="evaluator">Board evaluation function</param>
    /// <param name="legalMoves">Legal move generator</param>
    static member GameAISearch<'T>
        (board: 'T, depth: int, branching: int, evaluator: Func<'T, float>, legalMoves: Func<'T, IEnumerable<'T>>)
        =
        QuantumTreeSearch.forGameAI board depth branching evaluator.Invoke (fun state ->
            legalMoves.Invoke(state) |> Seq.toList)

    /// <summary>Create a decision problem tree search (C# helper).</summary>
    /// <typeparam name="T">Decision state type</typeparam>
    /// <param name="initialDecision">Starting decision state</param>
    /// <param name="steps">Number of decision steps</param>
    /// <param name="optionsPerStep">Options available per step</param>
    /// <param name="scorer">Function to score outcomes</param>
    /// <param name="nextOptions">Function to generate next options</param>
    static member DecisionProblem<'T>
        (
            initialDecision: 'T,
            steps: int,
            optionsPerStep: int,
            scorer: Func<'T, float>,
            nextOptions: Func<'T, IEnumerable<'T>>
        ) =
        QuantumTreeSearch.forDecisionProblem initialDecision steps optionsPerStep scorer.Invoke (fun state ->
            nextOptions.Invoke(state) |> Seq.toList)

    /// <summary>Estimate quantum resources for tree search (C# helper).</summary>
    /// <param name="maxDepth">Maximum search depth</param>
    /// <param name="branchingFactor">Expected branching factor</param>
    /// <returns>Resource estimate description</returns>
    static member EstimateTreeSearchResources(maxDepth: int, branchingFactor: int) =
        QuantumTreeSearch.estimateResources maxDepth branchingFactor

    /// <summary>Solve quantum tree search problem (C# helper).</summary>
    /// <typeparam name="T">State type</typeparam>
    /// <param name="problem">Tree search problem</param>
    /// <returns>Result with best move or error message</returns>
    static member SolveTreeSearch<'T>(problem: QuantumTreeSearch.TreeSearchProblem<'T>) =
        QuantumTreeSearch.solve problem

    // ============================================================================
    // QUANTUM CONSTRAINT SOLVER BUILDER EXTENSIONS
    // ============================================================================

    /// <summary>Create a simple quantum constraint solver problem (C# helper).</summary>
    /// <typeparam name="T">Domain value type</typeparam>
    /// <param name="searchSpaceSize">Size of search space</param>
    /// <param name="domain">Array of valid values</param>
    /// <param name="singleConstraint">Single constraint predicate</param>
    static member QuantumConstraintSolver<'T>
        (searchSpaceSize: int, domain: 'T[], singleConstraint: Func<IDictionary<int, 'T>, bool>)
        =
        let domainList = Array.toList domain

        let constraintFunc (m: Map<int, 'T>) =
            singleConstraint.Invoke(m :> IDictionary<int, 'T>)

        QuantumConstraintSolver.simple searchSpaceSize domainList constraintFunc

    /// <summary>Create a constraint solver for Sudoku-style problems (C# helper).</summary>
    /// <typeparam name="T">Domain value type</typeparam>
    /// <param name="gridSize">Size of the grid</param>
    /// <param name="domain">Array of valid values</param>
    /// <param name="constraints">Array of constraint predicates</param>
    static member SudokuStyleConstraints<'T>
        (gridSize: int, domain: 'T[], [<ParamArray>] constraints: Func<IDictionary<int, 'T>, bool>[])
        =
        let domainList = Array.toList domain

        let constraintList =
            constraints
            |> Array.map (fun f -> fun (m: Map<int, 'T>) -> f.Invoke(m :> IDictionary<int, 'T>))
            |> Array.toList

        QuantumConstraintSolver.forSudokuStyle gridSize domainList constraintList

    /// <summary>Create a constraint solver for N-Queens problems (C# helper).</summary>
    /// <typeparam name="T">Domain value type</typeparam>
    /// <param name="boardSize">Size of the board</param>
    /// <param name="domain">Array of valid values</param>
    /// <param name="constraints">Array of constraint predicates</param>
    static member NQueensConstraints<'T>
        (boardSize: int, domain: 'T[], [<ParamArray>] constraints: Func<IDictionary<int, 'T>, bool>[])
        =
        let domainList = Array.toList domain

        let constraintList =
            constraints
            |> Array.map (fun f -> fun (m: Map<int, 'T>) -> f.Invoke(m :> IDictionary<int, 'T>))
            |> Array.toList

        QuantumConstraintSolver.forNQueens boardSize domainList constraintList

    /// <summary>Estimate quantum resources for constraint solving (C# helper).</summary>
    /// <param name="searchSpaceSize">Size of search space</param>
    /// <returns>Resource estimate description</returns>
    static member EstimateConstraintSolverResources(searchSpaceSize: int) =
        QuantumConstraintSolver.estimateResources searchSpaceSize

    /// <summary>Solve quantum constraint problem (C# helper).</summary>
    /// <typeparam name="T">Domain value type</typeparam>
    /// <param name="problem">Constraint solving problem</param>
    /// <returns>Result with solution or error message</returns>
    static member SolveConstraints<'T>(problem: QuantumConstraintSolver.ConstraintProblem<'T>) =
        QuantumConstraintSolver.solve problem

    // ============================================================================
    // QUANTUM PATTERN MATCHER BUILDER EXTENSIONS
    // ============================================================================

    /// <summary>Create a simple quantum pattern matcher problem (C# helper).</summary>
    /// <typeparam name="T">Configuration type</typeparam>
    /// <param name="configurations">Array of configurations to search</param>
    /// <param name="pattern">Pattern matching predicate</param>
    static member QuantumPatternMatcher<'T>(configurations: 'T[], pattern: Func<'T, bool>) =
        QuantumPatternMatcher.simple (Array.toList configurations) pattern.Invoke

    /// <summary>Find all matching configurations (C# helper).</summary>
    /// <typeparam name="T">Configuration type</typeparam>
    /// <param name="configurations">Array of configurations</param>
    /// <param name="pattern">Pattern matching predicate</param>
    static member FindAllMatches<'T>(configurations: 'T[], pattern: Func<'T, bool>) =
        QuantumPatternMatcher.findAll (Array.toList configurations) pattern.Invoke

    /// <summary>Create a pattern matcher for configuration optimization (C# helper).</summary>
    /// <typeparam name="T">Configuration type</typeparam>
    /// <param name="configurations">Array of configurations</param>
    /// <param name="performanceCheck">Performance validation predicate</param>
    /// <param name="topN">Number of top configurations to return</param>
    static member ConfigurationOptimizer<'T>(configurations: 'T[], performanceCheck: Func<'T, bool>, topN: int) =
        QuantumPatternMatcher.forConfigOptimization (Array.toList configurations) performanceCheck.Invoke topN

    /// <summary>Create a pattern matcher for hyperparameter tuning (C# helper).</summary>
    /// <param name="searchSpaceSize">Number of hyperparameter combinations</param>
    /// <param name="evaluator">Function to evaluate hyperparameter sets by index</param>
    /// <param name="topN">Number of top hyperparameter sets to return</param>
    static member HyperparameterTuning(searchSpaceSize: int, evaluator: Func<int, bool>, topN: int) =
        QuantumPatternMatcher.forHyperparameterTuning searchSpaceSize evaluator.Invoke topN

    /// <summary>Create a pattern matcher for feature selection (C# helper).</summary>
    /// <typeparam name="T">Feature set type</typeparam>
    /// <param name="featureSets">Array of feature combinations</param>
    /// <param name="modelPerformance">Function to evaluate feature set quality</param>
    /// <param name="topN">Number of top feature sets to return</param>
    static member FeatureSelection<'T>(featureSets: 'T[], modelPerformance: Func<'T, bool>, topN: int) =
        QuantumPatternMatcher.forFeatureSelection (Array.toList featureSets) modelPerformance.Invoke topN

    /// <summary>Create a pattern matcher for A/B test variant selection (C# helper).</summary>
    /// <typeparam name="T">Variant type</typeparam>
    /// <param name="variants">Array of test variants</param>
    /// <param name="conversionCheck">Function to check variant performance</param>
    /// <param name="topN">Number of top variants to return</param>
    static member ABTestSelection<'T>(variants: 'T[], conversionCheck: Func<'T, bool>, topN: int) =
        QuantumPatternMatcher.forABTesting (Array.toList variants) conversionCheck.Invoke topN

    /// <summary>Estimate quantum resources for pattern matching (C# helper).</summary>
    /// <param name="searchSpaceSize">Size of search space</param>
    /// <param name="topN">Number of top matches</param>
    /// <returns>Resource estimate description</returns>
    static member EstimatePatternMatcherResources(searchSpaceSize: int, topN: int) =
        QuantumPatternMatcher.estimateResources searchSpaceSize topN

    /// <summary>Solve quantum pattern matching problem (C# helper).</summary>
    /// <typeparam name="T">Configuration type</typeparam>
    /// <param name="problem">Pattern matching problem</param>
    /// <returns>Result with matching configurations or error message</returns>
    static member SolvePatternMatch<'T>(problem: QuantumPatternMatcher.PatternProblem<'T>) =
        QuantumPatternMatcher.solve problem

    // ============================================================================
    // QUANTUM ARITHMETIC BUILDER EXTENSIONS (Phase 2: QFT-Based)
    // ============================================================================

    /// <summary>Perform quantum addition: a + b (C# helper).</summary>
    /// <param name="a">First operand</param>
    /// <param name="b">Second operand</param>
    /// <param name="qubits">Number of qubits (optional, defaults to 8)</param>
    /// <returns>Arithmetic operation to execute</returns>
    static member Add(a: int, b: int, [<Optional; DefaultParameterValue(8)>] qubits: int) =
        QuantumArithmeticOps.add a b qubits

    /// <summary>Perform modular addition: (a + b) mod N (C# helper).</summary>
    /// <param name="a">First operand</param>
    /// <param name="b">Second operand</param>
    /// <param name="modulus">Modulus N</param>
    /// <param name="qubits">Number of qubits (optional, defaults to 8)</param>
    /// <returns>Arithmetic operation to execute</returns>
    static member ModularAdd(a: int, b: int, modulus: int, [<Optional; DefaultParameterValue(8)>] qubits: int) =
        QuantumArithmeticOps.modularAdd a b modulus qubits

    /// <summary>Perform modular multiplication: (a * b) mod N (C# helper).</summary>
    /// <param name="a">First operand</param>
    /// <param name="b">Second operand</param>
    /// <param name="modulus">Modulus N</param>
    /// <param name="qubits">Number of qubits (optional, defaults to 8)</param>
    /// <returns>Arithmetic operation to execute</returns>
    static member ModularMultiply(a: int, b: int, modulus: int, [<Optional; DefaultParameterValue(8)>] qubits: int) =
        QuantumArithmeticOps.modularMultiply a b modulus qubits

    /// <summary>Perform modular exponentiation: (base^exponent) mod N (C# helper).</summary>
    /// <param name="baseValue">Base value</param>
    /// <param name="exponent">Exponent</param>
    /// <param name="modulus">Modulus N</param>
    /// <param name="qubits">Register qubits n; the circuit takes 2n + 5. Optional: the default (0) is the smallest register that holds the modulus</param>
    /// <returns>Arithmetic operation to execute</returns>
    static member ModularExponentiate
        (baseValue: int, exponent: int, modulus: int, [<Optional; DefaultParameterValue(0)>] qubits: int)
        =
        let register =
            if qubits > 0 then
                qubits
            else
                [ 2..30 ]
                |> List.tryFind (fun bits -> (1 <<< bits) >= modulus)
                |> Option.defaultValue 31

        QuantumArithmeticOps.modularExponentiate baseValue exponent modulus register

    /// <summary>Execute quantum arithmetic operation (C# helper).</summary>
    /// <param name="operation">Arithmetic operation to execute</param>
    /// <returns>Result with computed value or error message</returns>
    static member ExecuteArithmetic(operation: QuantumArithmeticOps.ArithmeticOperation) =
        QuantumArithmeticOps.execute operation

    // ==========================================================================
    // QPE EXACTNESS HELPERS (C#-friendly discriminated union factories)
    // ==========================================================================

    /// <summary>Create QPE exactness = Exact (C# helper).</summary>
    static member QpeExactnessExact() : Algorithms.QPE.Exactness = Algorithms.QPE.Exactness.Exact

    /// <summary>Create QPE exactness = Approximate(epsilon) (C# helper).</summary>
    /// <param name="epsilon">Phase/gate cutoff threshold</param>
    static member QpeExactnessApproximate(epsilon: float) : Algorithms.QPE.Exactness =
        Algorithms.QPE.Exactness.Approximate epsilon

    // ============================================================================
    // QUANTUM PERIOD FINDER BUILDER EXTENSIONS (Phase 2: Shor's Algorithm)
    // ============================================================================

    /// <summary>Factor an integer using Shor's algorithm (C# helper).</summary>
    /// <param name="number">Integer to factor</param>
    /// <param name="precision">Number of precision qubits (optional, defaults to 8)</param>
    /// <returns>Period finder problem to solve</returns>
    static member FactorInteger(number: int, [<Optional; DefaultParameterValue(8)>] precision: int) =
        QuantumPeriodFinder.factorInteger number precision

    /// <summary>Factor an integer using Shor's algorithm with explicit exactness (C# helper).</summary>
    static member FactorInteger(number: int, precision: int, exactness: Algorithms.QPE.Exactness) =
        QuantumPeriodFinder.factorInteger number precision
        |> Result.map (fun problem -> { problem with Exactness = exactness })

    /// <summary>Factor an integer using a specific base value (C# helper).</summary>
    /// <param name="number">Integer to factor</param>
    /// <param name="baseValue">Base for period finding</param>
    /// <param name="precision">Number of precision qubits (optional, defaults to 8)</param>
    /// <returns>Period finder problem to solve</returns>
    static member FactorIntegerWithBase
        (number: int, baseValue: int, [<Optional; DefaultParameterValue(8)>] precision: int)
        =
        QuantumPeriodFinder.factorIntegerWithBase number baseValue precision

    /// <summary>Factor an integer with base and explicit exactness (C# helper).</summary>
    static member FactorIntegerWithBase
        (number: int, baseValue: int, precision: int, exactness: Algorithms.QPE.Exactness)
        =
        QuantumPeriodFinder.factorIntegerWithBase number baseValue precision
        |> Result.map (fun problem -> { problem with Exactness = exactness })

    /// <summary>Break RSA encryption by factoring the modulus N (C# helper).</summary>
    /// <param name="rsaModulus">RSA modulus N = p * q</param>
    /// <returns>Period finder problem to solve</returns>
    static member BreakRSA(rsaModulus: int) = QuantumPeriodFinder.breakRSA rsaModulus

    /// <summary>Break RSA encryption with explicit exactness (C# helper).</summary>
    static member BreakRSA(rsaModulus: int, exactness: Algorithms.QPE.Exactness) =
        QuantumPeriodFinder.breakRSA rsaModulus
        |> Result.map (fun problem -> { problem with Exactness = exactness })

    /// <summary>Execute period finder problem to find factors (C# helper).</summary>
    /// <param name="problem">Period finder problem</param>
    /// <returns>Result with factors or error message</returns>
    static member ExecutePeriodFinder(problem: QuantumPeriodFinder.PeriodFinderProblem) =
        QuantumPeriodFinder.solve problem

    /// <summary>Execute period finder problem but override its exactness (C# helper).</summary>
    static member ExecutePeriodFinder
        (problem: QuantumPeriodFinder.PeriodFinderProblem, exactness: Algorithms.QPE.Exactness)
        =
        QuantumPeriodFinder.solve { problem with Exactness = exactness }

    // ============================================================================
    // QUANTUM PHASE ESTIMATOR BUILDER EXTENSIONS (Phase 2: QPE)
    // ============================================================================

    /// <summary>Estimate eigenphase of T gate (e^(iπ/4)) using QPE (C# helper).</summary>
    /// <param name="precision">Number of precision qubits (optional, defaults to 8)</param>
    /// <returns>Phase estimator problem to solve</returns>
    static member EstimateTGate([<Optional; DefaultParameterValue(8)>] precision: int) =
        QuantumPhaseEstimator.estimateTGate precision None

    /// <summary>Estimate eigenphase of T gate with explicit exactness (C# helper).</summary>
    static member EstimateTGate(precision: int, exactness: Algorithms.QPE.Exactness) =
        QuantumPhaseEstimator.estimateTGate precision None
        |> Result.map (fun problem -> { problem with Exactness = exactness })

    /// <summary>Estimate eigenphase of S gate (e^(iπ/2)) using QPE (C# helper).</summary>
    /// <param name="precision">Number of precision qubits (optional, defaults to 8)</param>
    /// <returns>Phase estimator problem to solve</returns>
    static member EstimateSGate([<Optional; DefaultParameterValue(8)>] precision: int) =
        QuantumPhaseEstimator.estimateSGate precision None

    /// <summary>Estimate eigenphase of S gate with explicit exactness (C# helper).</summary>
    static member EstimateSGate(precision: int, exactness: Algorithms.QPE.Exactness) =
        QuantumPhaseEstimator.estimateSGate precision None
        |> Result.map (fun problem -> { problem with Exactness = exactness })

    /// <summary>Estimate eigenphase of Phase gate P(θ) = e^(iθ) using QPE (C# helper).</summary>
    /// <param name="theta">Phase angle in radians</param>
    /// <param name="precision">Number of precision qubits (optional, defaults to 8)</param>
    /// <returns>Phase estimator problem to solve</returns>
    static member EstimatePhaseGate(theta: float, [<Optional; DefaultParameterValue(8)>] precision: int) =
        QuantumPhaseEstimator.estimatePhaseGate theta precision None

    /// <summary>Estimate eigenphase of Phase gate with explicit exactness (C# helper).</summary>
    static member EstimatePhaseGate(theta: float, precision: int, exactness: Algorithms.QPE.Exactness) =
        QuantumPhaseEstimator.estimatePhaseGate theta precision None
        |> Result.map (fun problem -> { problem with Exactness = exactness })

    /// <summary>Estimate eigenphase of Rotation-Z gate Rz(θ) = e^(-iθ/2)|0⟩ + e^(iθ/2)|1⟩ (C# helper).</summary>
    /// <param name="theta">Rotation angle in radians</param>
    /// <param name="precision">Number of precision qubits (optional, defaults to 8)</param>
    /// <returns>Phase estimator problem to solve</returns>
    static member EstimateRotationZ(theta: float, [<Optional; DefaultParameterValue(8)>] precision: int) =
        QuantumPhaseEstimator.estimateRotationZ theta precision None

    /// <summary>Estimate eigenphase of Rotation-Z gate with explicit exactness (C# helper).</summary>
    static member EstimateRotationZ(theta: float, precision: int, exactness: Algorithms.QPE.Exactness) =
        QuantumPhaseEstimator.estimateRotationZ theta precision None
        |> Result.map (fun problem -> { problem with Exactness = exactness })

    /// <summary>Execute phase estimator problem to find eigenvalue (C# helper).</summary>
    /// <param name="problem">Phase estimator problem</param>
    /// <returns>Result with phase and eigenvalue or error message</returns>
    static member ExecutePhaseEstimator(problem: QuantumPhaseEstimator.PhaseEstimatorProblem) =
        QuantumPhaseEstimator.estimate problem

    /// <summary>Execute phase estimator problem but override its exactness (C# helper).</summary>
    static member ExecutePhaseEstimator
        (problem: QuantumPhaseEstimator.PhaseEstimatorProblem, exactness: Algorithms.QPE.Exactness)
        =
        QuantumPhaseEstimator.estimate { problem with Exactness = exactness }

    // ============================================================================
    // COVERAGE OPTIMIZER EXTENSIONS (Quantum Set Cover)
    // ============================================================================

    /// <summary>Create a coverage option (shift, facility, service, etc.) (C# helper).</summary>
    /// <param name="id">Unique identifier for this option</param>
    /// <param name="coveredElements">Array of element indices this option covers (0-based)</param>
    /// <param name="cost">Cost of selecting this option</param>
    static member CoverageOption(id: string, coveredElements: int[], cost: float) : CoverageOptimizer.CoverageOption =
        {
            Id = id
            CoveredElements = Array.toList coveredElements
            Cost = cost
        }

    /// <summary>Solve a coverage optimization problem without blocking the calling thread (C# helper).</summary>
    /// <param name="universeSize">Total number of elements to cover</param>
    /// <param name="options">Array of coverage options</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="shots">Number of measurement shots (default: 1000)</param>
    /// <param name="cancellationToken">Token that cancels the optimization</param>
    /// <returns>Task with coverage solution or error</returns>
    /// <remarks>
    /// Uses QAOA-based quantum set cover optimization to find minimum-cost subsets
    /// that cover all required elements.
    ///
    /// **Business Use Cases:** Shift coverage, facility location, service coverage,
    /// network monitoring, test coverage.
    /// </remarks>
    static member CoverageProblemAsync
        (
            universeSize: int,
            options: CoverageOptimizer.CoverageOption[],
            backend: IQuantumBackend,
            [<OptionalArgument; DefaultParameterValue(1000)>] shots: int,
            [<Optional>] cancellationToken: CancellationToken
        ) : Task<QuantumResult<CoverageOptimizer.CoverageResult>> =
        let problem: CoverageOptimizer.CoverageProblem =
            {
                UniverseSize = universeSize
                Options = Array.toList options
                Backend = Some backend
                Shots = shots
            }

        CoverageOptimizer.solveAsync problem cancellationToken

    // ============================================================================
    // RESOURCE PAIRING EXTENSIONS (Quantum Matching)
    // ============================================================================

    /// <summary>Create a compatibility score between two participants (C# helper).</summary>
    /// <param name="participant1">First participant</param>
    /// <param name="participant2">Second participant</param>
    /// <param name="weight">Compatibility score (higher = better match)</param>
    static member PairingCompatibility
        (participant1: string, participant2: string, weight: float)
        : ResourcePairing.Compatibility =
        {
            Participant1 = participant1
            Participant2 = participant2
            Weight = weight
        }

    /// <summary>Solve a resource pairing problem without blocking the calling thread (C# helper).</summary>
    /// <param name="participants">Array of participant identifiers</param>
    /// <param name="compatibilities">Array of compatibility scores</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="shots">Number of measurement shots (default: 1000)</param>
    /// <param name="cancellationToken">Token that cancels the optimization</param>
    /// <returns>Task with the best sampled pairings or error</returns>
    /// <remarks>
    /// Uses QAOA-based quantum maximum weight matching to sample 1:1 pairings of high total
    /// compatibility; PairingResult.WasRepaired and PairingResult.Sampling say whether
    /// classical repair changed the sample and how it stood among the shots.
    ///
    /// **Business Use Cases:** Recruiting, mentoring, trading, healthcare, ride-sharing.
    /// </remarks>
    static member PairingProblemAsync
        (
            participants: string[],
            compatibilities: ResourcePairing.Compatibility[],
            backend: IQuantumBackend,
            [<OptionalArgument; DefaultParameterValue(1000)>] shots: int,
            [<Optional>] cancellationToken: CancellationToken
        ) : Task<QuantumResult<ResourcePairing.PairingResult>> =
        let problem: ResourcePairing.PairingProblem =
            {
                Participants = Array.toList participants
                Compatibilities = Array.toList compatibilities
                Backend = Some backend
                Shots = shots
            }

        ResourcePairing.solveAsync problem cancellationToken

    // ============================================================================
    // PACKING OPTIMIZER EXTENSIONS (Quantum Bin Packing)
    // ============================================================================

    /// <summary>Create a packing item (C# helper).</summary>
    /// <param name="id">Unique identifier for this item</param>
    /// <param name="size">Size/weight of the item</param>
    static member PackingItem(id: string, size: float) : PackingOptimizer.PackingItem = { Id = id; Size = size }

    /// <summary>Solve a packing optimization problem without blocking the calling thread (C# helper).</summary>
    /// <param name="items">Array of items to pack</param>
    /// <param name="binCapacity">Maximum capacity per bin/container</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="shots">Number of measurement shots (default: 1000)</param>
    /// <param name="cancellationToken">Token that cancels the optimization</param>
    /// <returns>Task with bin assignments or error</returns>
    /// <remarks>
    /// Uses QAOA-based quantum bin packing optimization to assign items to bins
    /// minimizing the total number of bins used.
    ///
    /// **Business Use Cases:** Container loading, VM placement, warehouse management,
    /// batch job scheduling, stock cutting.
    /// </remarks>
    static member PackingProblemAsync
        (
            items: PackingOptimizer.PackingItem[],
            binCapacity: float,
            backend: IQuantumBackend,
            [<OptionalArgument; DefaultParameterValue(1000)>] shots: int,
            [<Optional>] cancellationToken: CancellationToken
        ) : Task<QuantumResult<PackingOptimizer.PackingResult>> =
        let problem: PackingOptimizer.PackingProblem =
            {
                Items = Array.toList items
                BinCapacity = binCapacity
                Backend = Some backend
                Shots = shots
            }

        PackingOptimizer.solveAsync problem cancellationToken

    // ============================================================================
    // FLUID FLOW (quantum lattice Boltzmann)
    // ============================================================================

    /// <summary>
    /// A validated fluid-flow problem in physical units: the same checks and choices as the
    /// F# <c>fluidFlow { }</c> builder (lattice, time step, flow-speed limit).
    /// </summary>
    /// <param name="domain">Length of the domain along each axis (m)</param>
    /// <param name="cells">Cells along each axis, each a power of 2, all cells square</param>
    /// <param name="diffusivity">Diffusivity (m²/s), positive</param>
    /// <param name="velocity">Uniform flow velocity (m/s), one component per axis; at rest when null</param>
    /// <param name="duration">Simulated time (s)</param>
    /// <param name="release">What is in the domain at time zero, e.g. <c>FluidFlow.Release.NewGaussianPlume(...)</c></param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="boundaries">Boundary per axis (<c>QuantumLatticeBoltzmann.Boundary.NoFlux</c> or <c>.Periodic</c>); periodic when null</param>
    /// <param name="shots">Shots on a simulator; a cloud backend measures its own shot count</param>
    /// <param name="ancillaReuse">Reuse the collision ancillas with mid-circuit resets</param>
    static member FluidFlowProblem
        (
            domain: float[],
            cells: int[],
            diffusivity: float,
            velocity: float[],
            duration: float,
            release: FluidFlow.Release,
            backend: IQuantumBackend,
            [<Optional; DefaultParameterValue(null: FluidFlow.Boundary[])>] boundaries: FluidFlow.Boundary[],
            [<Optional; DefaultParameterValue(10_000)>] shots: int,
            [<Optional; DefaultParameterValue(false)>] ancillaReuse: bool
        ) : QuantumResult<FluidFlow.FlowProblem> =
        FluidFlow.problemOf
            {
                Domain = domain
                Cells = cells
                Boundaries = Option.ofObj boundaries
                Diffusivity = diffusivity
                Velocity = Option.ofObj velocity
                Duration = duration
                TimeSteps = None
                Lattice = None
                Release = Some release
                AncillaReuse = ancillaReuse
                Shots = shots
                Backend = ValueSome backend
            }

    /// <summary>Qubits, gates and post-selection bounds of a fluid-flow circuit; runs nothing.</summary>
    static member EstimateFluidFlow(problem: FluidFlow.FlowProblem) : QuantumResult<FluidFlow.FlowEstimate> =
        FluidFlow.estimate problem

    /// <summary>Run a fluid-flow problem on its backend (enables async/await).</summary>
    static member SolveFluidFlowAsync
        (problem: FluidFlow.FlowProblem, [<Optional>] cancellationToken: CancellationToken)
        : Task<QuantumResult<FluidFlow.FlowSolution>> =
        FluidFlow.solveAsync problem cancellationToken

    // ============================================================================
    // WING LIFT (potential flow by HHL)
    // ============================================================================

    /// <summary>
    /// A validated wing-lift problem in physical units: the same checks as the F#
    /// <c>wingLift { }</c> builder (attached, incompressible flow).
    /// </summary>
    /// <param name="airfoil">Wing section, e.g. <c>WingLift.Airfoil.NewNaca4("2412")</c> or <c>WingLift.Airfoil.FlatPlate</c></param>
    /// <param name="chord">Chord length (m)</param>
    /// <param name="angleOfAttack">Angle of attack (degrees)</param>
    /// <param name="airspeed">Airspeed (m/s)</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="span">Wing span (m); section results only when null</param>
    /// <param name="panels">Panels along the chord, a power of 2</param>
    /// <param name="eigenvalueQubits">Qubits of the HHL eigenvalue register</param>
    /// <param name="airDensity">Air density (kg/m³)</param>
    /// <param name="speedOfSound">Speed of sound (m/s)</param>
    static member WingLiftProblem
        (
            airfoil: WingLift.Airfoil,
            chord: float,
            angleOfAttack: float,
            airspeed: float,
            backend: IQuantumBackend,
            [<Optional>] span: Nullable<float>,
            [<Optional; DefaultParameterValue(4)>] panels: int,
            [<Optional; DefaultParameterValue(6)>] eigenvalueQubits: int,
            [<Optional; DefaultParameterValue(1.225)>] airDensity: float,
            [<Optional; DefaultParameterValue(340.3)>] speedOfSound: float
        ) : QuantumResult<WingLift.LiftProblem> =
        WingLift.problemOf
            {
                Airfoil = if isNull (box airfoil) then None else Some airfoil
                Chord = chord
                Span = if span.HasValue then ValueSome span.Value else ValueNone
                AngleOfAttack = angleOfAttack
                Airspeed = airspeed
                AirDensity = airDensity
                SpeedOfSound = speedOfSound
                Panels = panels
                EigenvalueQubits = eigenvalueQubits
                Backend = ValueSome backend
            }

    /// <summary>Qubits and gates of a wing-lift circuit; runs nothing.</summary>
    static member EstimateWingLift(problem: WingLift.LiftProblem) : QuantumResult<WingLift.LiftEstimate> =
        WingLift.estimate problem

    /// <summary>Run a wing-lift problem on its backend (enables async/await).</summary>
    static member SolveWingLiftAsync
        (problem: WingLift.LiftProblem, [<Optional>] cancellationToken: CancellationToken)
        : Task<QuantumResult<WingLift.LiftSolution>> =
        WingLift.solveAsync problem cancellationToken

// ============================================================================
// QUANTUM BACKEND EXTENSIONS - Task-based Async for C#
// ============================================================================

/// <summary>
/// C# extensions for IQuantumBackend to enable Task-based async/await.
/// </summary>
/// <remarks>
/// Example (C#):
/// <code>
/// var backend = BackendAbstraction.CreateFromWorkspace(workspace, "ionq.simulator");
/// var result = await backend.ExecuteToStateAsync(circuit);
///
/// if (result.IsOk())
/// {
///     var state = result.GetOkValue();
/// }
/// else
/// {
///     Console.WriteLine($"Error: {result.GetErrorValue()}");
/// }
/// </code>
/// </remarks>
[<Extension>]
module QuantumBackendCSharpExtensions =

    /// <summary>
    /// Execute circuit and get quantum state, the cancellation token being optional
    /// (the interface's own ExecuteToStateAsync requires one).
    /// </summary>
    /// <param name="backend">The quantum backend</param>
    /// <param name="circuit">The circuit to execute</param>
    /// <param name="cancellationToken">Cancels the execution</param>
    /// <returns>Task with Result containing quantum state or error</returns>
    /// <remarks>
    /// The returned Result can be checked using extension methods:
    /// - result.IsOk() - Returns true if execution succeeded
    /// - result.IsError() - Returns true if execution failed
    /// - result.GetOkValue() - Gets the quantum state (throws if error)
    /// - result.GetErrorValue() - Gets the error (throws if ok)
    /// - result.GetOkValueOrDefault(defaultValue) - Gets value or default
    /// </remarks>
    [<Extension>]
    let ExecuteToStateAsync
        (backend: IQuantumBackend)
        (circuit: ICircuit)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<QuantumState, QuantumError>> =
        backend.ExecuteToStateAsync circuit cancellationToken

    /// <summary>
    /// Get backend name (C# property helper).
    /// </summary>
    /// <param name="backend">The quantum backend</param>
    /// <returns>Backend name (e.g., "Local Simulator", "IonQ Simulator")</returns>
    [<Extension>]
    let GetName (backend: IQuantumBackend) : string = backend.Name

    /// <summary>
    /// Check if backend supports a specific operation (C# helper).
    /// </summary>
    /// <param name="backend">The quantum backend</param>
    /// <param name="operation">The operation to check</param>
    /// <returns>True if supported, false otherwise</returns>
    [<Extension>]
    let CheckSupportsOperation (backend: IQuantumBackend) (operation: QuantumOperation) : bool =
        backend.SupportsOperation operation

// ============================================================================
// MODEL SERIALIZATION EXTENSIONS - Task-based Async for C#
// ============================================================================

/// <summary>
/// C# extensions for ModelSerialization to enable Task-based async/await.
/// </summary>
/// <remarks>
/// These extensions use native Task-based async for zero-bridging C# interop.
/// </remarks>
[<Extension>]
module ModelSerializationCSharpExtensions =
    open FSharp.Azure.Quantum.MachineLearning

    /// <summary>
    /// Save VQC model asynchronously using C# Task (enables async/await).
    /// </summary>
    [<Extension>]
    let SaveVQCModelAsync
        (filePath: string)
        (parameters: float array)
        (finalLoss: float)
        (numQubits: int)
        (featureMapType: string)
        (featureMapDepth: int)
        (variationalFormType: string)
        (variationalFormDepth: int)
        (note: string option)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<unit, string>> =
        task {
            let! result =
                ModelSerialization.saveVQCModelAsync
                    filePath
                    parameters
                    finalLoss
                    numQubits
                    featureMapType
                    featureMapDepth
                    variationalFormType
                    variationalFormDepth
                    note
                    cancellationToken

            return Result.mapError (fun (e: QuantumError) -> e.Message) result
        }

// ============================================================================
// QUANTUM CHEMISTRY EXTENSIONS - Task-based Async for C#
// ============================================================================

/// <summary>
/// C# extensions for QuantumChemistry to enable Task-based async/await.
/// </summary>
[<Extension>]
module QuantumChemistryCSharpExtensions =
    open FSharp.Azure.Quantum.QuantumChemistry

    /// <summary>
    /// Load molecule from XYZ file asynchronously using C# Task.
    /// </summary>
    [<Extension>]
    let FromXYZAsync
        (filePath: string)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<Molecule, QuantumError>> =
        Molecule.fromXyzFileAsync filePath cancellationToken

    /// <summary>
    /// Save molecule to XYZ file asynchronously using C# Task.
    /// </summary>
    [<Extension>]
    let SaveXYZAsync
        (filePath: string)
        (molecule: Molecule)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<unit, QuantumError>> =
        Molecule.saveToXyzFileAsync filePath molecule cancellationToken

    /// <summary>
    /// Load molecule from FCIDump file asynchronously using C# Task.
    /// </summary>
    [<Extension>]
    let FromFCIDumpAsync
        (filePath: string)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<Molecule, QuantumError>> =
        Molecule.fromFciDumpFileAsync filePath cancellationToken

// ============================================================================
// SVM MODEL SERIALIZATION EXTENSIONS - Task-based Async for C#
// ============================================================================

/// <summary>
/// C# extensions for SVMModelSerialization to enable Task-based async/await.
/// </summary>
[<Extension>]
module SVMModelSerializationCSharpExtensions =
    open FSharp.Azure.Quantum.MachineLearning

    /// <summary>
    /// Save SVM model asynchronously using C# Task.
    /// </summary>
    [<Extension>]
    let SaveSVMModelAsync
        (filePath: string)
        (model: QuantumKernelSVM.SVMModel)
        (note: string option)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<unit, string>> =
        task {
            let! result =
                SVMModelSerialization.saveSVMModelAsync filePath model note cancellationToken

            return Result.mapError (fun (e: QuantumError) -> e.Message) result
        }

    /// <summary>
    /// Load SVM model asynchronously using C# Task.
    /// </summary>
    [<Extension>]
    let LoadSVMModelAsync
        (filePath: string)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<QuantumKernelSVM.SVMModel, string>> =
        task {
            let! result = SVMModelSerialization.loadSVMModelAsync filePath cancellationToken
            return Result.mapError (fun (e: QuantumError) -> e.Message) result
        }

    /// <summary>
    /// Save multi-class SVM model asynchronously using C# Task.
    /// </summary>
    [<Extension>]
    let SaveMultiClassSVMModelAsync
        (filePath: string)
        (model: MultiClassSVM.MultiClassModel)
        (note: string option)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<unit, string>> =
        task {
            let! result =
                SVMModelSerialization.saveMultiClassSVMModelAsync filePath model note cancellationToken

            return Result.mapError (fun (e: QuantumError) -> e.Message) result
        }

    /// <summary>
    /// Load multi-class SVM model asynchronously using C# Task.
    /// </summary>
    [<Extension>]
    let LoadMultiClassSVMModelAsync
        (filePath: string)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<Result<MultiClassSVM.MultiClassModel, string>> =
        task {
            let! result =
                SVMModelSerialization.loadMultiClassSVMModelAsync filePath cancellationToken

            return Result.mapError (fun (e: QuantumError) -> e.Message) result
        }

// ============================================================================
// OPTION PRICING EXTENSIONS - Task-based Async for C#
// ============================================================================

/// <summary>
/// C# extensions for OptionPricing to enable Task-based async/await.
/// </summary>
/// <remarks>
/// Each prices with 6 qubits, 5 Grover iterations and 1000 shots; CSharpBuilders has the
/// overloads that take those three.
///
/// Example usage (C#):
/// <code>
/// using FSharp.Azure.Quantum;
/// using static FSharp.Azure.Quantum.CSharpBuilders;
///
/// // Simple: local simulation
/// var result = await OptionPricingExtensions.PriceEuropeanPutAsync(100.0, 105.0, 0.05, 0.2, 1.0, localBackend);
///
/// if (result.IsOk())
/// {
///     var price = result.GetOkValue();
///     Console.WriteLine($"Option Price: ${price.Price:F2}");
///     Console.WriteLine($"Confidence Interval: ±${price.ConfidenceInterval:F2}");
///     Console.WriteLine($"Quantum Speedup: {price.Speedup:F1}x");
///     Console.WriteLine($"Qubits Used: {price.QubitsUsed}");
/// }
///
/// // Advanced: Use IonQ cloud backend
/// var ionqBackend = BackendAbstraction.CreateIonQBackend(...);
/// var cloudResult = await OptionPricingExtensions.PriceEuropeanPutAsync(100.0, 105.0, 0.05, 0.2, 1.0, ionqBackend, cancellationToken);
/// </code>
/// </remarks>
[<Extension>]
module OptionPricingExtensions =

    /// <summary>
    /// Price European put option asynchronously using C# Task (enables async/await).
    /// </summary>
    /// <param name="spotPrice">Current price of underlying asset (S₀)</param>
    /// <param name="strikePrice">Strike price of the option (K)</param>
    /// <param name="riskFreeRate">Risk-free interest rate (annualized, r)</param>
    /// <param name="volatility">Volatility of underlying asset (annualized, σ)</param>
    /// <param name="timeToExpiry">Time to expiry in years (T)</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="cancellationToken">Cancels the pricing</param>
    /// <returns>Task with option price result or error</returns>
    /// <remarks>
    /// **RULE1 COMPLIANCE**: Backend parameter is REQUIRED (not optional).
    ///
    /// Payoff: max(K - S_T, 0)
    ///
    /// Uses Quantum Monte Carlo for quadratic speedup over classical methods.
    /// </remarks>
    [<Extension>]
    let PriceEuropeanPutAsync
        (spotPrice: float)
        (strikePrice: float)
        (riskFreeRate: float)
        (volatility: float)
        (timeToExpiry: float)
        (backend: Core.BackendAbstraction.IQuantumBackend)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<QuantumResult<OptionPricing.OptionPrice>> =

        OptionPricing.priceEuropeanPutAsync
            spotPrice
            strikePrice
            riskFreeRate
            volatility
            timeToExpiry
            6
            5
            1000
            backend
            cancellationToken

    /// <summary>
    /// Price Asian call option asynchronously using C# Task (enables async/await).
    /// </summary>
    /// <param name="spotPrice">Current price of underlying asset (S₀)</param>
    /// <param name="strikePrice">Strike price of the option (K)</param>
    /// <param name="riskFreeRate">Risk-free interest rate (annualized, r)</param>
    /// <param name="volatility">Volatility of underlying asset (annualized, σ)</param>
    /// <param name="timeToExpiry">Time to expiry in years (T)</param>
    /// <param name="timeSteps">Number of time steps for path averaging</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="cancellationToken">Cancels the pricing</param>
    /// <returns>Task with option price result or error</returns>
    /// <remarks>
    /// **RULE1 COMPLIANCE**: Backend parameter is REQUIRED (not optional).
    ///
    /// Payoff: max(Avg(S_t) - K, 0)
    ///
    /// Asian options average the price over time, reducing volatility exposure.
    /// Uses Quantum Monte Carlo for quadratic speedup.
    /// </remarks>
    [<Extension>]
    let PriceAsianCallAsync
        (spotPrice: float)
        (strikePrice: float)
        (riskFreeRate: float)
        (volatility: float)
        (timeToExpiry: float)
        (timeSteps: int)
        (backend: Core.BackendAbstraction.IQuantumBackend)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<QuantumResult<OptionPricing.OptionPrice>> =

        OptionPricing.priceAsianCallAsync
            spotPrice
            strikePrice
            riskFreeRate
            volatility
            timeToExpiry
            timeSteps
            6
            5
            1000
            backend
            cancellationToken

    /// <summary>
    /// Price Asian put option asynchronously using C# Task (enables async/await).
    /// </summary>
    /// <param name="spotPrice">Current price of underlying asset (S₀)</param>
    /// <param name="strikePrice">Strike price of the option (K)</param>
    /// <param name="riskFreeRate">Risk-free interest rate (annualized, r)</param>
    /// <param name="volatility">Volatility of underlying asset (annualized, σ)</param>
    /// <param name="timeToExpiry">Time to expiry in years (T)</param>
    /// <param name="timeSteps">Number of time steps for path averaging</param>
    /// <param name="backend">Quantum backend (REQUIRED - RULE1 compliance)</param>
    /// <param name="cancellationToken">Cancels the pricing</param>
    /// <returns>Task with option price result or error</returns>
    /// <remarks>
    /// **RULE1 COMPLIANCE**: Backend parameter is REQUIRED (not optional).
    ///
    /// Payoff: max(K - Avg(S_t), 0)
    ///
    /// Asian options average the price over time, reducing volatility exposure.
    /// Uses Quantum Monte Carlo for quadratic speedup.
    /// </remarks>
    [<Extension>]
    let PriceAsianPutAsync
        (spotPrice: float)
        (strikePrice: float)
        (riskFreeRate: float)
        (volatility: float)
        (timeToExpiry: float)
        (timeSteps: int)
        (backend: Core.BackendAbstraction.IQuantumBackend)
        ([<Optional>] cancellationToken: CancellationToken)
        : Task<QuantumResult<OptionPricing.OptionPrice>> =

        OptionPricing.priceAsianPutAsync
            spotPrice
            strikePrice
            riskFreeRate
            volatility
            timeToExpiry
            timeSteps
            6
            5
            1000
            backend
            cancellationToken
