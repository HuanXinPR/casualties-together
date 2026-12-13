using System;
using System.Reflection;
using System.Threading;

namespace Together;

// 无皮肤、零编译期依赖的 CUCoreLib 1.2.0+ 反射桥接层。
// BepInEx 可能同时加载新旧多份 CUCoreLib/CUCoreUI 程序集，且 1.2+ 的 CUCoreUI 命名空间与 Open 重载均有调整；
// 本类通过 AssemblyLoad 事件驱动零分配缓存，始终选取最高已加载版本并严格校验 host 重载兼容性，
// 在未安装、版本低于 1.2、重载不兼容或打开异常时安全返回 null，让调用方无损回退内置 IMGUI。
internal static class CoreUiBridge {
    static readonly Version MinUiVersion = new Version(1, 2);
    static Type _ui;
    static volatile bool _dirty = true;
    static int _generation;

    static CoreUiBridge() {
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
    }

    static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args) {
        _dirty = true;
        Interlocked.Increment(ref _generation);
    }

    internal static int Generation => Volatile.Read(ref _generation);

    internal static Type Type(string fullName) {
        if (string.IsNullOrEmpty(fullName))
            return null;
        Type best = null;
        Version bestVersion = null;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies()) {
            if (!IsCoreAssembly(assembly, out Version version))
                continue;
            Type type;
            try {
                type = assembly.GetType(fullName, false);
            } catch (Exception) {
                continue;
            }
            if (type == null)
                continue;
            if (best == null || version > bestVersion) {
                best = type;
                bestVersion = version;
            }
        }
        return best;
    }

    internal static Type Ui {
        get {
            if (!_dirty)
                return _ui;
            _dirty = false;
            _ui = FindUi(AppDomain.CurrentDomain.GetAssemblies());
            return _ui;
        }
    }

    internal static object OpenScreen(string json, object host) {
        Type ui = Ui;
        if (ui == null || json == null)
            return null;
        MethodInfo open = PickOpen(ui, host?.GetType());
        if (open == null)
            return null;
        try {
            return open.Invoke(null, OpenArgs(open, json, host));
        } catch (TargetInvocationException ex) {
            log.warn("CUCoreUI.Open failed, falling back to IMGUI: " + (ex.InnerException ?? ex).Message);
            return null;
        } catch (Exception ex) {
            log.warn("CUCoreUI.Open failed, falling back to IMGUI: " + ex.Message);
            return null;
        }
    }

    static Type FindUi(Assembly[] loaded) {
        Type best = null;
        Version bestVersion = null;
        bool bestExact = false;
        for (int i = 0; i < loaded.Length; i++) {
            Assembly assembly = loaded[i];
            if (!IsCoreAssembly(assembly, out Version version))
                continue;
            // 仅启用 1.2.0+（或无版本号开发构建）；旧版 1.0/1.1 静默跳过以回退内置 IMGUI
            if (version.Major > 0 && version < MinUiVersion)
                continue;
            Type exact = null;
            try {
                exact = assembly.GetType("CUCoreLib.Helpers.CUCoreUI", false);
            } catch (Exception) {
            }
            Type type = (PickOpen(exact, typeof(object)) ?? PickOpen(exact, null)) != null ? exact : FindUiByName(assembly);
            if (type == null)
                continue;
            bool exactHit = type == exact;
            if (best == null || version > bestVersion || (version == bestVersion && exactHit && !bestExact)) {
                best = type;
                bestVersion = version;
                bestExact = exactHit;
            }
        }
        return best;
    }

    static Type FindUiByName(Assembly assembly) {
        Type[] types;
        try {
            types = assembly.GetTypes();
        } catch (ReflectionTypeLoadException ex) {
            types = ex.Types;
        } catch (Exception) {
            return null;
        }
        if (types == null)
            return null;
        for (int i = 0; i < types.Length; i++) {
            Type type = types[i];
            if (type == null || type.Name != "CUCoreUI")
                continue;
            if ((PickOpen(type, typeof(object)) ?? PickOpen(type, null)) != null)
                return type;
        }
        return null;
    }

    static MethodInfo PickOpen(Type type, Type hostType) {
        if (type == null)
            return null;
        MethodInfo best = null;
        int bestScore = int.MaxValue;
        // 仅选取公开静态 Open，排除 ref/out 参数并在传入 host 时严格校验第 2 参可接收该 host，避免打开按钮失灵的假面板
        foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public)) {
            if (method.Name != "Open" || method.IsGenericMethodDefinition)
                continue;
            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length == 0 || ps[0].ParameterType != typeof(string) || ps[0].ParameterType.IsByRef)
                continue;

            bool hasByRef = false;
            bool extraMissingDefault = false;
            for (int i = 1; i < ps.Length; i++) {
                if (ps[i].ParameterType.IsByRef) {
                    hasByRef = true;
                    break;
                }
                if (i >= 2 && !ps[i].HasDefaultValue)
                    extraMissingDefault = true;
            }
            if (hasByRef)
                continue;

            int rank;
            if (hostType != null) {
                if (ps.Length < 2)
                    continue;
                Type second = ps[1].ParameterType;
                if (second == typeof(object))
                    rank = 0;
                else if (hostType != typeof(object) && second.IsAssignableFrom(hostType))
                    rank = 1;
                else
                    continue;
            } else {
                if (ps.Length == 1)
                    rank = 0;
                else if (ps[1].ParameterType == typeof(object))
                    rank = 1;
                else if (ps[1].HasDefaultValue || !ps[1].ParameterType.IsValueType)
                    rank = 2;
                else
                    continue;
            }

            int score = rank * 100 + (extraMissingDefault ? 50 : 0) + ps.Length;
            if (score < bestScore) {
                bestScore = score;
                best = method;
            }
        }
        return best;
    }

    static object[] OpenArgs(MethodInfo open, string json, object host) {
        ParameterInfo[] ps = open.GetParameters();
        object[] args = new object[ps.Length];
        args[0] = json;
        for (int i = 1; i < ps.Length; i++) {
            ParameterInfo p = ps[i];
            Type want = p.ParameterType;
            if (i == 1 && host != null && (want == typeof(object) || want.IsAssignableFrom(host.GetType()))) {
                args[i] = host;
                continue;
            }
            if (p.HasDefaultValue && p.DefaultValue != DBNull.Value) {
                args[i] = p.DefaultValue;
                continue;
            }
            if (want.IsValueType && Nullable.GetUnderlyingType(want) == null)
                args[i] = Activator.CreateInstance(want);
            else
                args[i] = null;
        }
        return args;
    }

    static bool IsCoreAssembly(Assembly assembly, out Version version) {
        version = new Version(0, 0);
        AssemblyName name;
        try {
            name = assembly.GetName();
        } catch (Exception) {
            return false;
        }
        string n = name.Name;
        if (string.IsNullOrEmpty(n))
            return false;
        bool core = string.Equals(n, "CUCoreLib", StringComparison.OrdinalIgnoreCase)
            || string.Equals(n, "CUCoreUI", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("CUCoreLib.", StringComparison.OrdinalIgnoreCase);
        if (!core)
            return false;
        version = name.Version ?? version;
        return true;
    }
}
