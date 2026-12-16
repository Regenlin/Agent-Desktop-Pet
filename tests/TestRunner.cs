using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace AgentPet.Tests
{
    public class AssertException : Exception { public AssertException(string m) : base(m) { } }

    public static class Assert
    {
        public static void True(bool cond, string msg) { if (!cond) throw new AssertException(msg); }
        public static void Equal<T>(T expected, T actual, string msg)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new AssertException(msg + " — expected <" + expected + "> got <" + actual + ">");
        }
        public static void Near(double expected, double actual, double tol, string msg)
        {
            if (Math.Abs(expected - actual) > tol) throw new AssertException(msg + " — expected " + expected + "±" + tol + " got " + actual);
        }
    }

    /// <summary>Tiny reflection-based runner: every public static void Test*() in AgentPet.Tests.</summary>
    public static class TestRunner
    {
        public static int Main(string[] args)
        {
            string filter = args.Length > 0 ? args[0] : null;
            var tests = typeof(TestRunner).Assembly.GetTypes()
                .Where(t => t.Namespace == "AgentPet.Tests")
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Where(m => m.Name.StartsWith("Test") && m.GetParameters().Length == 0)
                .Where(m => filter == null || (m.DeclaringType.Name + "." + m.Name).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(m => m.DeclaringType.Name).ThenBy(m => m.Name)
                .ToList();
            int passed = 0, failed = 0;
            foreach (var m in tests)
            {
                var name = m.DeclaringType.Name + "." + m.Name;
                try
                {
                    m.Invoke(null, null);
                    passed++;
                    Console.WriteLine("PASS " + name);
                }
                catch (TargetInvocationException ex)
                {
                    failed++;
                    var inner = ex.InnerException ?? ex;
                    Console.WriteLine("FAIL " + name + ": " + inner.Message);
                    if (!(inner is AssertException)) Console.WriteLine(inner.StackTrace);
                }
            }
            Console.WriteLine();
            Console.WriteLine(string.Format("{0} passed, {1} failed, {2} total", passed, failed, passed + failed));
            return failed == 0 ? 0 : 1;
        }
    }
}
