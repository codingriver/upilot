using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Parses YAML test case files into in-memory definitions.
    /// </summary>
    public sealed class YamlTestCaseParser
    {
        private readonly FlowYamlCodec _codec;

        public YamlTestCaseParser()
        {
            _codec = new FlowYamlCodec();
        }

        /// <summary>
        /// Parses a YAML file from disk.
        /// </summary>
        public TestCaseDefinition ParseFile(string yamlPath)
        {
            if (string.IsNullOrWhiteSpace(yamlPath) || !yamlPath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            {
                throw new UPilotFlowException(ErrorCodes.TestCasePathInvalid, $"Test case path is invalid: {yamlPath}");
            }

            if (!File.Exists(yamlPath))
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseFileNotFound, $"Test case file does not exist: {yamlPath}");
            }

            string yamlText = File.ReadAllText(yamlPath);
            return Parse(yamlText, yamlPath);
        }

        /// <summary>
        /// Parses YAML text into a test case definition.
        /// </summary>
        public TestCaseDefinition Parse(string yamlText, string sourcePath="")
            => ParseInternal(yamlText, sourcePath, null, false);

        // Import owns exact source coordinates. Only an explicitly mapped native wait
        // may defer its templated duration until the frozen row has been rendered once.
        internal TestCaseDefinition ParseForImport(string yamlText, string sourcePath,
            FlowYamlSourceDocument document, bool deferWaitDuration)
            => ParseInternal(yamlText, sourcePath, document, deferWaitDuration);

        private TestCaseDefinition ParseInternal(string yamlText, string sourcePath,
            FlowYamlSourceDocument document, bool deferWaitDuration)
        {
            if (string.IsNullOrWhiteSpace(yamlText))
            {
                throw new UPilotFlowException(ErrorCodes.YamlParseError, "YAML content cannot be empty.");
            }

            Dictionary<string, object> root;
            try
            {
                object raw = _codec.DeserializeObject(yamlText);
                root = YamlObjectReader.AsMap(raw, "root");
            }
            catch (Exception ex)
            {
                throw new UPilotFlowException(ErrorCodes.YamlParseError, $"YAML parse failed: {ex.Message}", ex);
            }

            var allowed = new HashSet<string>(new[] { "schemaVersion", "name", "subtitle", "description", "tags", "fixture", "data", "steps", "finallyTimeoutMs", "caseTimeoutMs", "expectedResult", "expectedErrorCodes" }, StringComparer.Ordinal);
            foreach (string key in root.Keys)
                if (!allowed.Contains(key)) throw new FormatException("FLOW_YAML_UNKNOWN_FIELD:" + key);
            var definition = new TestCaseDefinition
            {
                SchemaVersion = YamlObjectReader.GetNullableInt(root, "schemaVersion", true) ?? throw new FormatException("FLOW_YAML_SCHEMA_REQUIRED"),
                Name = YamlObjectReader.GetString(root, "name", true),
                Subtitle = YamlObjectReader.GetString(root, "subtitle", false)?.Trim() ?? string.Empty,
                FinallyTimeoutMs = YamlObjectReader.GetNullableInt(root, "finallyTimeoutMs", false),
                CaseTimeoutMs = YamlObjectReader.GetNullableInt(root, "caseTimeoutMs", false),
                ExpectedResult = root.ContainsKey("expectedResult") ? YamlObjectReader.GetString(root, "expectedResult", true) : null,
                ExpectedErrorCodes = YamlObjectReader.GetStringList(root, "expectedErrorCodes"),
                Description = YamlObjectReader.GetString(root, "description", false) ?? string.Empty,
                SourceFile = sourcePath,
                Tags = YamlObjectReader.GetStringList(root, "tags"),
                Fixture = ParseFixture(root),
                Data = ParseDataSource(root),
                Steps = ParseSteps(YamlObjectReader.GetSequence(root, "steps", true), "steps"),
            };

            if (root.ContainsKey("finallyTimeoutMs") && !definition.FinallyTimeoutMs.HasValue
                || root.ContainsKey("caseTimeoutMs") && !definition.CaseTimeoutMs.HasValue
                || definition.FinallyTimeoutMs <= 0 || definition.CaseTimeoutMs <= 0)
                throw new FormatException("FLOW_YAML_TIMEOUT_INVALID: timeout must be a positive integer in milliseconds.");
            TestCaseSchemaValidator.ValidateForImport(definition, document, deferWaitDuration);
            return definition;
        }

        private static FixtureDefinition ParseFixture(Dictionary<string, object> root)
        {
            if (!root.TryGetValue("fixture", out object fixtureValue) || fixtureValue == null)
            {
                return new FixtureDefinition();
            }

            Dictionary<string, object> fixture = YamlObjectReader.AsMap(fixtureValue, "fixture");
            return new FixtureDefinition
            {
                Setup = ParseSteps(YamlObjectReader.GetSequence(fixture, "setup", false), "fixture.setup"),
                Teardown = ParseSteps(YamlObjectReader.GetSequence(fixture, "teardown", false), "fixture.teardown"),
                HostWindow = ParseHostWindow(YamlObjectReader.GetMap(fixture, "host_window", false)),
            };
        }

        private static HostWindowDefinition ParseHostWindow(Dictionary<string, object> map)
        {
            if (map == null)
            {
                return null;
            }

            return new HostWindowDefinition
            {
                Type = YamlObjectReader.GetString(map, "type", true),
                ReopenIfOpen = YamlObjectReader.GetBool(map, "reopen_if_open", false, true),
            };
        }

        private static DataSourceDefinition ParseDataSource(Dictionary<string, object> root)
        {
            if (!root.TryGetValue("data", out object dataValue) || dataValue == null)
            {
                return new DataSourceDefinition();
            }

            Dictionary<string, object> data = YamlObjectReader.AsMap(dataValue, "data");
            var definition = new DataSourceDefinition
            {
                FromCsv = YamlObjectReader.GetString(data, "from_csv", false),
                FromJson = YamlObjectReader.GetString(data, "from_json", false),
            };

            List<object> rows = YamlObjectReader.GetSequence(data, "rows", false);
            if (rows != null)
            {
                foreach (object rowValue in rows)
                {
                    Dictionary<string, object> row = YamlObjectReader.AsMap(rowValue, "data.rows[]");
                    var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (KeyValuePair<string, object> pair in row)
                    {
                        normalized[pair.Key] = pair.Value?.ToString() ?? string.Empty;
                    }

                    definition.Rows.Add(normalized);
                }
            }

            return definition;
        }

        private static List<StepDefinition> ParseSteps(List<object> stepValues, string path)
        {
            var results = new List<StepDefinition>();
            if (stepValues == null)
            {
                return results;
            }

            for (int index = 0; index < stepValues.Count; index++)
            {
                Dictionary<string, object> map = YamlObjectReader.AsMap(stepValues[index], $"{path}[{index}]");
                if (map.TryGetValue("fastcapturetarget", out var captureTarget) && !(captureTarget is string))
                    throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "fastcapturetarget must be a non-null string.");
                var step = new StepDefinition
                {
                    Name = YamlObjectReader.GetString(map, "name", false),
                    FastCaptureTarget = captureTarget as string,
                    Action = YamlObjectReader.GetString(map, "action", false),
                    Selector = YamlObjectReader.GetString(map, "selector", false),
                    Value = YamlObjectReader.GetString(map, "value", false),
                    Expected = YamlObjectReader.GetString(map, "expected", false),
                    Timeout = YamlObjectReader.GetString(map, "timeout", false),
                    Duration = YamlObjectReader.GetString(map, "duration", false),
                    If = ParseCondition(YamlObjectReader.GetMap(map, "if", false)),
                    RepeatWhile = ParseLoop(YamlObjectReader.GetMap(map, "repeat_while", false), $"{path}[{index}].repeat_while"),
                };

                foreach (KeyValuePair<string, object> pair in map)
                {
                    if (pair.Value == null || IsKnownStepKey(pair.Key))
                    {
                        continue;
                    }

                    step.Parameters[pair.Key] = pair.Value.ToString();
                }

                results.Add(step);
            }

            return results;
        }

        private static bool IsKnownStepKey(string key)
        {
            switch (key)
            {
                case "fastcapturetarget":
                case "name":
                case "action":
                case "selector":
                case "value":
                case "expected":
                case "timeout":
                case "duration":
                case "if":
                case "repeat_while":
                    return true;
                default:
                    return false;
            }
        }

        private static ConditionDefinition ParseCondition(Dictionary<string, object> map)
        {
            if (map == null)
            {
                return null;
            }

            string exists = YamlObjectReader.GetString(map, "exists", false);
            string notExists = YamlObjectReader.GetString(map, "not_exists", false);
            if (string.IsNullOrWhiteSpace(exists) == string.IsNullOrWhiteSpace(notExists))
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "Condition must specify exactly one of 'exists' or 'not_exists'.");
            }

            return new ConditionDefinition
            {
                Exists = exists,
                NotExists = notExists,
            };
        }

        private static LoopDefinition ParseLoop(Dictionary<string, object> map, string path)
        {
            if (map == null)
            {
                return null;
            }

            return new LoopDefinition
            {
                Condition = ParseCondition(YamlObjectReader.GetMap(map, "condition", true)),
                Steps = ParseSteps(YamlObjectReader.GetSequence(map, "steps", true), path + ".steps"),
                MaxIterations = YamlObjectReader.GetInt(map, "max_iterations", false, 1000),
            };
        }
    }

    public static class TestCaseSchemaValidator
    {
        public static void Validate(TestCaseDefinition definition)
            => ValidateForImport(definition, null, false);

        internal static void ValidateForImport(TestCaseDefinition definition,
            FlowYamlSourceDocument document, bool deferWaitDuration)
        {
            if (definition == null)
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "Test case cannot be null.");
            }

            if (string.IsNullOrWhiteSpace(definition.Name))
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "Test case name cannot be empty.");
            }

            if (definition.SchemaVersion != UPilotFlowSchema.CurrentVersion)
            {
                throw new UPilotFlowException(
                    ErrorCodes.TestCaseSchemaInvalid,
                    $"Unsupported schemaVersion {definition.SchemaVersion}; the current version is {UPilotFlowSchema.CurrentVersion}.");
            }

            if (definition.Steps == null || definition.Steps.Count == 0)
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Test case {definition.Name} must contain at least one step.");
            }

            if (definition.Fixture?.HostWindow != null && string.IsNullOrWhiteSpace(definition.Fixture.HostWindow.Type))
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Test case {definition.Name} fixture.host_window.type cannot be empty.");
            }

            int dataSources = 0;
            if (definition.Data.HasInlineRows)
            {
                dataSources++;
            }

            if (!string.IsNullOrWhiteSpace(definition.Data.FromCsv))
            {
                dataSources++;
            }

            if (!string.IsNullOrWhiteSpace(definition.Data.FromJson))
            {
                dataSources++;
            }

            if (dataSources > 1)
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Test case {definition.Name} may declare only one data source.");
            }

            ValidateSteps(definition.Steps, "steps", document, deferWaitDuration);
            ValidateSteps(definition.Fixture.Setup, "fixture.setup", document, deferWaitDuration);
            ValidateSteps(definition.Fixture.Teardown, "fixture.teardown", document, deferWaitDuration);
        }

        private static void ValidateSteps(List<StepDefinition> steps, string path,
            FlowYamlSourceDocument document, bool deferWaitDuration)
        {
            if (steps == null)
            {
                return;
            }

            for (int index = 0; index < steps.Count; index++)
            {
                ValidateStep(steps[index], path + "[" + index + "]", document, deferWaitDuration);
            }
        }

        private static void ValidateStep(StepDefinition step, string path,
            FlowYamlSourceDocument document, bool deferWaitDuration)
        {
            string stepName = string.IsNullOrWhiteSpace(step.Name) ? step.Action ?? "unnamed" : step.Name;
            bool hasAction = !string.IsNullOrWhiteSpace(step.Action);
            bool hasLoop = step.RepeatWhile != null;

            if (!hasAction && !hasLoop)
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"步骤 {stepName} 缺少 action 或 repeat_while");
            }

            if (hasAction && hasLoop)
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Step {stepName} cannot declare both repeat_while and action.");
            }

            // Validate syntax at schema time, while leaving range validation to the
            // execution phase. This keeps malformed values such as "abc" out of the
            // plan without changing step-level handling for values such as "601s".
            ValidateTiming(step.Timeout, stepName, "timeout", path, document, false);
            ValidateTiming(step.Duration, stepName, "duration", path, document,
                document != null && deferWaitDuration && step.Action == "wait" && TemplateRenderer.HasVariables(step.Duration));

            if (step.If != null && (string.IsNullOrWhiteSpace(step.If.Exists) == string.IsNullOrWhiteSpace(step.If.NotExists)))
            {
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Step {stepName} if condition must specify exactly one of 'exists' or 'not_exists'.");
            }

            if (step.RepeatWhile != null)
            {
                if (step.RepeatWhile.Condition == null || (string.IsNullOrWhiteSpace(step.RepeatWhile.Condition.Exists) == string.IsNullOrWhiteSpace(step.RepeatWhile.Condition.NotExists)))
                {
                    throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Loop condition in step {stepName} must specify exactly one of 'exists' or 'not_exists'.");
                }

                if (step.RepeatWhile.Steps == null || step.RepeatWhile.Steps.Count == 0)
                {
                    throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Step {stepName} loop body cannot be empty.");
                }

                if (step.RepeatWhile.MaxIterations < 1 || step.RepeatWhile.MaxIterations > 1000)
                {
                    throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"步骤 {stepName} 的 max_iterations 超出范围");
                }

                ValidateSteps(step.RepeatWhile.Steps, path + ".repeat_while.steps", document, deferWaitDuration);
            }
        }

        private static void ValidateTiming(string literal, string stepName, string field, string stepPath,
            FlowYamlSourceDocument document, bool deferred)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(literal) && !DurationParser.IsWellFormed(literal) && !deferred)
                    throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Step {stepName} has an invalid {field} literal: {literal}");
            }
            catch (UPilotFlowException exception) when (document != null)
            {
                string path = stepPath + "." + field;
                var location = document.Locate(path);
                throw new FlowYamlImportFailure(exception.ErrorCode, path,
                    "Timing literal is invalid; original schema exception is retained.", location.Line, location.Column, exception);
            }
        }
    }

    public static class TestDataResolver
    {
        public static List<Dictionary<string, string>> ResolveRows(TestCaseDefinition definition)
        {
            if (definition.Data == null)
            {
                return new List<Dictionary<string, string>> { new Dictionary<string, string>(StringComparer.Ordinal) };
            }

            if (definition.Data.HasInlineRows)
            {
                return CloneRows(definition.Data.Rows);
            }

            if (!string.IsNullOrWhiteSpace(definition.Data.FromCsv))
            {
                return LoadCsv(definition.SourceFile, definition.Data.FromCsv);
            }

            if (!string.IsNullOrWhiteSpace(definition.Data.FromJson))
            {
                return LoadJson(definition.SourceFile, definition.Data.FromJson);
            }

            return new List<Dictionary<string, string>> { new Dictionary<string, string>(StringComparer.Ordinal) };
        }

        private static List<Dictionary<string, string>> CloneRows(List<Dictionary<string, string>> rows)
        {
            var results = new List<Dictionary<string, string>>();
            foreach (Dictionary<string, string> row in rows)
            {
                results.Add(new Dictionary<string, string>(row, StringComparer.Ordinal));
            }

            return results;
        }

        private static string ResolveDataPath(string sourceFile, string relativePath)
        {
            if (Path.IsPathRooted(relativePath))
            {
                return Path.GetFullPath(relativePath);
            }

            string baseDirectory = ResolveSourceDirectory(sourceFile);
            return Path.GetFullPath(Path.Combine(baseDirectory, relativePath));
        }

        private static string ResolveSourceDirectory(string sourceFile)
        {
            if (string.IsNullOrWhiteSpace(sourceFile))
            {
                throw new UPilotFlowException(
                    ErrorCodes.TestCasePathInvalid,
                    "A source path is required when resolving an external data file.");
            }

            return Path.GetDirectoryName(Path.GetFullPath(sourceFile));
        }

        private static List<Dictionary<string, string>> LoadCsv(string sourceFile, string relativePath)
        {
            string path = ResolveDataPath(sourceFile, relativePath);
            if (!File.Exists(path))
            {
                throw new UPilotFlowException(ErrorCodes.TestDataFileNotFound, $"Data file does not exist: {path}");
            }

            string[] lines;
            using (var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true))
            {
                var allLines = new List<string>();
                while (!reader.EndOfStream)
                {
                    allLines.Add(reader.ReadLine());
                }

                lines = allLines.ToArray();
            }

            return ParseCsvLines(lines, path);
        }

        // All CSV readers use the same strict, lossless field contract.
        internal static List<Dictionary<string, string>> ParseCsvLines(string[] lines, string path)
        {
            if (lines.Length == 0)
            {
                return new List<Dictionary<string, string>>();
            }

            List<string> headers = SplitCsvLine(lines[0]);
            if ((headers.Count > 1024 || headers.Exists(string.IsNullOrWhiteSpace)
                || new HashSet<string>(headers, StringComparer.Ordinal).Count != headers.Count))
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "CSV headers must be nonempty, unique ordinal keys, with at most 1024 columns.");
            var rows = new List<Dictionary<string, string>>();
            for (int index = 1; index < lines.Length; index++)
            {
                if (string.IsNullOrWhiteSpace(lines[index]))
                {
                    continue;
                }

                List<string> values = SplitCsvLine(lines[index]);
                if (values.Count != headers.Count)
                {
                    throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, $"Data file {path} column count is inconsistent.");
                }

                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int column = 0; column < headers.Count; column++)
                {
                    row[headers[column]] = values[column];
                }

                rows.Add(row);
                if (rows.Count > 1024)
                    throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "External data exceeds 1024 rows.");
            }

            return rows;
        }

        private static List<string> SplitCsvLine(string line)
        {
            var values = new List<string>();
            var current = new StringBuilder();
            bool inQuotes = false;
            bool quoteClosed = false;

            for (int index = 0; index < line.Length; index++)
            {
                char ch = line[index];
                if (ch == '"')
                {
                    if (inQuotes && index + 1 < line.Length && line[index + 1] == '"')
                    {
                        current.Append('"');
                        index++;
                        continue;
                    }

                    if (!inQuotes && (current.Length != 0 || quoteClosed))
                        throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "CSV quotes must enclose one complete field on the same physical line.");
                    inQuotes = !inQuotes;
                    if (!inQuotes) quoteClosed = true;
                    continue;
                }

                if (ch == ',' && !inQuotes)
                {
                    values.Add(current.ToString());
                    current.Clear();
                    quoteClosed = false;
                    continue;
                }

                if (quoteClosed)
                    throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "CSV characters after a closing quote are unsupported.");
                current.Append(ch);
            }

            if (inQuotes)
                throw new UPilotFlowException(ErrorCodes.TestCaseSchemaInvalid, "CSV has an unmatched quote; multiline fields are unsupported.");
            values.Add(current.ToString());
            return values;
        }

        private static List<Dictionary<string, string>> LoadJson(string sourceFile, string relativePath)
        {
            string path = ResolveDataPath(sourceFile, relativePath);
            if (!File.Exists(path))
            {
                throw new UPilotFlowException(ErrorCodes.TestDataFileNotFound, $"Data file does not exist: {path}");
            }

            string jsonText = File.ReadAllText(path);
            try
            {
                return ParseJsonRows(jsonText);
            }
            catch (Exception ex)
            {
                throw new UPilotFlowException(ErrorCodes.TestDataFileNotFound, $"Data file {path} parse failed: {ex.Message}", ex);
            }
        }

        internal static List<Dictionary<string, string>> ParseJsonRows(string jsonText)
        {
            var codec = new FlowYamlCodec();
            object raw = codec.DeserializeObject(jsonText);
            List<object> items = YamlObjectReader.AsSequence(raw, "json");
            var rows = new List<Dictionary<string, string>>();
            foreach (object item in items)
            {
                Dictionary<string, object> map = YamlObjectReader.AsMap(item, "json[]");
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, object> pair in map)
                    row[pair.Key] = pair.Value?.ToString() ?? string.Empty;
                rows.Add(row);
            }
            return rows;
        }
    }

    public static class TemplateRenderer
    {
        private static readonly Regex VariableRegex = new Regex(@"{{\s*([A-Za-z0-9_.-]+)\s*}}", RegexOptions.Compiled);
        internal static bool HasVariables(string value) => value != null && VariableRegex.IsMatch(value);

        public static string Render(string template, IReadOnlyDictionary<string, string> variables, string stepName)
        {
            if (string.IsNullOrEmpty(template))
            {
                return template;
            }

            return VariableRegex.Replace(template, match =>
            {
                string name = match.Groups[1].Value;
                if (variables == null || !variables.TryGetValue(name, out string value))
                {
                    throw new UPilotFlowException(ErrorCodes.TestDataVariableMissing, $"步骤 {stepName} 缺少变量 {name}");
                }

                return value ?? string.Empty;
            });
        }
    }

    public static class DurationParser
    {
        private static readonly Regex DurationRegex = new Regex(@"^(?<value>\d+(\.\d+)?)(?<unit>ms|s)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsWellFormed(string literal)
        {
            return !string.IsNullOrWhiteSpace(literal) && DurationRegex.IsMatch(literal.Trim());
        }

        public static int ParseToMilliseconds(string literal, string stepName)
        {
            if (!IsWellFormed(literal))
            {
                throw new UPilotFlowException(ErrorCodes.DurationLiteralInvalid, $"Duration literal in step {stepName} is invalid.");
            }

            Match match = DurationRegex.Match(literal.Trim());
            decimal value = decimal.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture);
            decimal multiplier = match.Groups["unit"].Value == "s" ? 1000m : 1m;
            int milliseconds = (int)Math.Round(value * multiplier, MidpointRounding.AwayFromZero);
            if (milliseconds < 0 || milliseconds > 600000)
            {
                throw new UPilotFlowException(ErrorCodes.DurationLiteralInvalid, $"Invalid duration literal: {literal}");
            }

            return milliseconds;
        }
    }

    /// <summary>
    /// Compiles selector strings into structured selector expressions.
    /// </summary>


    /// <summary>
    /// Builds executable plans from parsed case definitions.
    /// </summary>


    public static class YamlObjectReader
    {
        public static Dictionary<string, object> GetMap(Dictionary<string, object> map, string key, bool required)
        {
            if (!map.TryGetValue(key, out object value) || value == null)
            {
                if (required)
                {
                    throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} has an invalid type.");
                }

                return null;
            }

            return AsMap(value, key);
        }

        public static List<object> GetSequence(Dictionary<string, object> map, string key, bool required)
        {
            if (!map.TryGetValue(key, out object value) || value == null)
            {
                if (required)
                {
                    throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} has an invalid type.");
                }

                return null;
            }

            return AsSequence(value, key);
        }

        public static string GetString(Dictionary<string, object> map, string key, bool required)
        {
            if (!map.TryGetValue(key, out object value) || value == null)
            {
                if (required)
                {
                    throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} has an invalid type.");
                }

                return null;
            }

            return value.ToString();
        }

        public static int GetInt(Dictionary<string, object> map, string key, bool required, int defaultValue)
        {
            if (!map.TryGetValue(key, out object value) || value == null)
            {
                if (required)
                {
                    throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} has an invalid type.");
                }

                return defaultValue;
            }

            if (int.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }

            throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} has an invalid type.");
        }

        public static int? GetNullableInt(Dictionary<string, object> map, string key, bool required)
        {
            if (!map.TryGetValue(key, out object value) || value == null)
            {
                if (required)
                {
                    throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} has an invalid type.");
                }

                return null;
            }

            if (int.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }

            throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} has an invalid type.");
        }

        public static bool GetBool(Dictionary<string, object> map, string key, bool required, bool defaultValue)
        {
            if (!map.TryGetValue(key, out object value) || value == null)
            {
                if (required)
                {
                    throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} must be a boolean.");
                }

                return defaultValue;
            }

            if (value is bool boolValue)
            {
                return boolValue;
            }

            if (bool.TryParse(value.ToString(), out bool parsed))
            {
                return parsed;
            }

            throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {key} must be a boolean.");
        }

        public static List<string> GetStringList(Dictionary<string, object> map, string key)
        {
            List<object> values = GetSequence(map, key, false);
            var results = new List<string>();
            if (values == null)
            {
                return results;
            }

            foreach (object value in values)
            {
                results.Add(value?.ToString() ?? string.Empty);
            }

            return results;
        }

        public static Dictionary<string, object> AsMap(object value, string path)
        {
            if (value is Dictionary<object, object> objectMap)
            {
                var result = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (KeyValuePair<object, object> pair in objectMap)
                {
                    result[pair.Key.ToString()] = pair.Value;
                }

                return result;
            }

            if (value is Dictionary<string, object> stringMap)
            {
                return new Dictionary<string, object>(stringMap, StringComparer.Ordinal);
            }

            throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {path} has an invalid type.");
        }

        public static List<object> AsSequence(object value, string path)
        {
            if (value is List<object> list)
            {
                return list;
            }

            if (value is IEnumerable<object> enumerable)
            {
                return new List<object>(enumerable);
            }

            throw new UPilotFlowException(ErrorCodes.YamlFieldTypeInvalid, $"Field {path} has an invalid type.");
        }
    }
}
