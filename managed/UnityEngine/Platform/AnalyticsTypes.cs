using System;
using System.Collections;

namespace UnityEngine.Analytics
{
    public enum AnalyticsResult
    {
        Ok = 0,
        NotInitialized = 1,
        AnalyticsDisabled = 2,
        TooManyItems = 3,
        SizeLimitReached = 4,
        TooManyRequests = 5,
        InvalidData = 6,
        UnsupportedPlatform = 7,
    }

    public partial interface IAnalytic
    {
        bool TryGatherData(out IData data, [global::System.Diagnostics.CodeAnalysis.@NotNullWhenAttribute(false)] out Exception error);

        public partial interface IData
        {
        }

        public partial struct DataList<T> : IEnumerable, IData where T : struct
        {
            readonly T[] m_Data;

            public DataList(T[] datas) => m_Data = datas;

            public IEnumerator GetEnumerator() => m_Data.GetEnumerator();
        }
    }
}
