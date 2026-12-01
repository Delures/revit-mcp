using System;

namespace RevitMCP.Shared.Dimensions
{
    /// <summary>
    /// Normalizes Revit 2023 Reference.CreateLinkReference stable representations.
    /// In Revit 2023, CreateLinkReference produces '&lt;instUid&gt;:RVTLINK/&lt;typeUid&gt;:&lt;elemId&gt;:...'
    /// which NewDimension rejects, whereas ':0:RVTLINK:&lt;elemId&gt;:...' succeeds.
    /// </summary>
    public static class LinkReferenceNormalizer
    {
        private const string BrokenLinkToken = ":RVTLINK/";
        private const string WorkingLinkToken = ":0:RVTLINK";

        public static string NormalizeStableRepresentation(string? stableRepresentation)
        {
            if (string.IsNullOrEmpty(stableRepresentation))
            {
                return string.Empty;
            }

            string s = stableRepresentation!;
            int idx = s.IndexOf(BrokenLinkToken, StringComparison.Ordinal);
            if (idx < 0)
            {
                return s;
            }

            int afterPrefix = idx + BrokenLinkToken.Length;
            int colonAfterTypeUid = s.IndexOf(':', afterPrefix);
            if (colonAfterTypeUid <= afterPrefix)
            {
                return s;
            }

            return s.Substring(0, idx) + WorkingLinkToken + s.Substring(colonAfterTypeUid);
        }
    }
}
