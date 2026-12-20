namespace CodingRiver.UPilot.Flow
{
    // These are authored identities, also retained in accepted plans and receipts.
    public static class FlowOfficialUiToolkit
    {
        public const string Driver63 = "uitoolkit-official-6.3";
        public const string Driver64 = "uitoolkit-official-6.4";

#if UNITY_6000_3
        public const string EditorSdk = "6.3";
        public const string EditorDriver = Driver63;
#else
        public const string EditorSdk = "6.4";
        public const string EditorDriver = Driver64;
#endif

        public static string DriverSdk(string driver) => driver switch
        {
            Driver63 => "6.3",
            Driver64 => "6.4",
            _ => null
        };

        public static string Provider(string sdk, bool input = false) =>
            "unity.editor.ui-test-framework/" + sdk + (input ? "+input-system/1" : "");

        public static string Session(string sdk, bool input = false) =>
            "unity.ui-test-framework/" + sdk + (input ? "+input-system/1" : "");

        public static bool Matches(string provider, string session, string sdk, bool input = false) =>
            provider == Provider(sdk, input) && session == Session(sdk, input);

        public static bool IsOfficial(string provider, string session, bool input = false) =>
            Matches(provider, session, "6.3", input) || Matches(provider, session, "6.4", input);
    }
}
