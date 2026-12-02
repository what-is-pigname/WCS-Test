using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AgvInterface.Tests.Framework
{
    public class AssertionException : Exception
    {
        public AssertionException(string message) : base(message) { }
    }

    public static class Assert
    {
        public static void IsTrue(bool condition, string message = null)
        {
            if (!condition)
                throw new AssertionException(message ?? "Assert.IsTrue failed.");
        }

        public static void IsFalse(bool condition, string message = null)
        {
            if (condition)
                throw new AssertionException(message ?? "Assert.IsFalse failed.");
        }

        public static void AreEqual<T>(T expected, T actual, string message = null)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                string desc = message != null ? message + " | " : string.Empty;
                throw new AssertionException(desc + "Expected: <" + expected + ">, Actual: <" + actual + ">");
            }
        }

        public static void IsNotNull(object obj, string message = null)
        {
            if (obj == null)
                throw new AssertionException(message ?? "Assert.IsNotNull failed.");
        }

        public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string message = null)
            where TException : Exception
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (TException ex)
            {
                return ex;
            }
            catch (Exception ex)
            {
                throw new AssertionException((message ?? "ThrowsAsync") + ": Unexpected " + ex.GetType().Name);
            }

            throw new AssertionException((message ?? "ThrowsAsync") + ": Expected " + typeof(TException).Name);
        }
    }
}
