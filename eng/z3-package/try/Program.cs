using System;
using System.Runtime.InteropServices;
using Microsoft.Z3;

using var context = new Context();
var x = context.MkBVConst("x", 32);
var solver = context.MkSolver();

solver.Assert(context.MkNot(context.MkEq(context.MkBVXOR(x, x), context.MkBV(0, 32))));
var proof = solver.Check();

solver.Reset();
solver.Assert(context.MkBVSLT(context.MkBVAdd(x, context.MkBV(1, 32)), x));
var overflow = solver.Check();
var value = overflow == Status.SATISFIABLE ? solver.Model.Eval(x).ToString() : "none";

Console.WriteLine($"{RuntimeInformation.RuntimeIdentifier} | Z3 {Microsoft.Z3.Version.FullVersion} | x ^ x == 0: {proof} | x + 1 < x: {overflow} at {value}");
return proof == Status.UNSATISFIABLE && value == int.MaxValue.ToString() ? 0 : 1;
