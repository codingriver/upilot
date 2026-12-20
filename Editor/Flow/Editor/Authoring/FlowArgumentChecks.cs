using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Pure common checks. The framework owns diagnostics and failure reporting.</summary>
    public static class FlowArgumentChecks
    {
        public static void Require(bool condition, string field, string code, string message)
        {
            if (!condition) throw new FlowArgumentValidationException(code, field, message);
        }
        public static void NotBlank(string value, string field, string code = "FLOW_ARGUMENT_BLANK") =>
            Require(!string.IsNullOrWhiteSpace(value), field, code, field + " must contain non-whitespace text.");
        public static void InRange(long value, long minimum, long maximum, string field, string code = "FLOW_ARGUMENT_RANGE") =>
            Require(value >= minimum && value <= maximum, field, code, field + " is outside the inclusive range.");
        public static void InRange(double value, double minimum, double maximum, string field, string code = "FLOW_ARGUMENT_RANGE") =>
            Require(!double.IsNaN(value) && !double.IsInfinity(value) && value >= minimum && value <= maximum,
                field, code, field + " must be finite and within the inclusive range.");
        public static void OneOf<T>(T value, IEnumerable<T> choices, string field, string code = "FLOW_ARGUMENT_CHOICE")
        {
            if (choices == null) throw new ArgumentNullException(nameof(choices));
            foreach (var choice in choices) if (EqualityComparer<T>.Default.Equals(value, choice)) return;
            throw new FlowArgumentValidationException(code, field, field + " is not an allowed value.");
        }
        public static void Unique<T>(IEnumerable<T> values, string field, string code = "FLOW_ARGUMENT_DUPLICATE")
        {
            if (values == null) throw new FlowArgumentValidationException(code, field, field + " must be a collection.");
            var seen = new HashSet<T>(); int index = 0;
            foreach (var value in values)
            {
                Require(seen.Add(value), field + "[" + index + "]", code, field + " must contain unique values.");
                index++;
            }
        }
    }
}
