namespace SmallGo.Lisp;

public sealed class LispEnv {
    private readonly Dictionary<string, LVal> _vars = new();
    public readonly LispEnv? Parent;

    public LispEnv(LispEnv? parent = null) {
        Parent = parent;
    }

    public bool TryGet(string name, out LVal? value) {
        for (var env = this; env != null; env = env.Parent) {
            if (env._vars.TryGetValue(name, out var v)) {
                value = v;
                return true;
            }
        }
        value = null;
        return false;
    }

    public LVal? Lookup(string name) => TryGet(name, out var v) ? v : null;

    public void Define(string name, LVal value) => _vars[name] = value;

    /// <summary>Assigns an existing binding (set!). Returns false when the symbol is unbound.</summary>
    public bool Set(string name, LVal value) {
        for (var env = this; env != null; env = env.Parent) {
            if (env._vars.ContainsKey(name)) {
                env._vars[name] = value;
                return true;
            }
        }
        return false;
    }

    public IEnumerable<string> Names {
        get {
            foreach (var kv in _vars) yield return kv.Key;
        }
    }
}
