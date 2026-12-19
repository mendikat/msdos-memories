using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Emu.Core.Snapshots;

/// <summary>
/// Objetos que no se guardan en la instantánea sino que se vuelven a conectar al cargarla (imágenes de disco,
/// carpetas del anfitrión, ficheros abiertos...): al guardar se describen con una clave; al cargar, la clave da el
/// objeto nuevo.
/// </summary>
public interface ISnapshotResolver
{
    /// <summary>Clave del objeto si es externo; null si se guarda como los demás.</summary>
    string? ExternalKey(object value);

    /// <summary>El objeto que corresponde a una clave guardada.</summary>
    object? Resolve(string key);
}

/// <summary>
/// Guarda y restaura un grafo de objetos completo por reflexión: todos los campos de instancia (también privados y de
/// solo lectura) de todos los objetos alcanzables, con sus referencias compartidas y ciclos. Los delegados se guardan
/// como objeto destino + método (así los eventos programados con lambdas sobreviven), los diccionarios y conjuntos se
/// reconstruyen (sus códigos hash no valen de un proceso a otro), los objetos de los campos estáticos de los
/// ensamblados del emulador se enlazan con los del proceso que carga, y los de la interfaz (ensamblados ajenos) se
/// omiten. La instantánea solo vale para la misma compilación del emulador (<see cref="BuildId"/>).
/// </summary>
public static class ObjectGraph
{
    const int Magic = 0x4D444D47;

    enum Kind : byte { Object, Array, String, External, Static, Delegate, Dictionary, HashSet, NoOpAction, Lock, Type }

    enum ComparerKind : byte { Default, Ordinal, OrdinalIgnoreCase }

    /// <summary>
    /// Identificador de la compilación: los MVID de los ensamblados del emulador. Siempre los mismos, cargándolos si
    /// hace falta: con los que hubiera cargados en ese momento cambiaba según lo que se hubiera usado antes (guardar
    /// sin haber tocado Emu.Storage y cargar después, p. ej.) y la instantánea se rechazaba como de otra versión.
    /// </summary>
    public static string BuildId => _buildId.Value;

    static readonly Lazy<string> _buildId = new(() => string.Join("-", BuildAssemblies
        .Select(LoadOrNull).OfType<Assembly>()
        .Select(a => a.ManifestModule.ModuleVersionId.ToString("N")[..8])));

    /// <summary>Por orden alfabético, como se calculaba antes.</summary>
    static readonly string[] BuildAssemblies = ["Emu.Config", "Emu.Core", "Emu.Hardware", "Emu.HostFs", "Emu.Machine", "Emu.Storage"];

    static Assembly? LoadOrNull(string name)
    {
        try { return Assembly.Load(name); }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException) { return null; }
    }

    static IEnumerable<Assembly> EmulatorAssemblies() =>
        AppDomain.CurrentDomain.GetAssemblies().Where(a => IsEmulatorAssembly(a.GetName().Name));

    /// <summary>Ensamblados cuyo estado forma parte de la máquina (la interfaz, Emu.App, queda fuera).</summary>
    static bool IsEmulatorAssembly(string? name) =>
        name is not null && name.StartsWith("Emu.", StringComparison.Ordinal) && name is not ("Emu.App" or "Emu.Tests" or "Emu.Boot");

    static bool IsForeign(Type type)
    {
        while (type.IsArray) type = type.GetElementType()!;
        string? name = type.Assembly.GetName().Name;
        if (name is null) return true;
        if (IsEmulatorAssembly(name)) return false;
        return !(name.StartsWith("System", StringComparison.Ordinal) || name is "mscorlib" or "netstandard");
    }

    static readonly Lock StaticsLock = new();
    static Dictionary<object, (Type Type, string Field)>? _statics;

    /// <summary>Objetos de los campos estáticos de los ensamblados del emulador (tablas, singletons, lambdas sin capturas).</summary>
    static Dictionary<object, (Type Type, string Field)> Statics()
    {
        lock (StaticsLock)
        {
            if (_statics != null) return _statics;
            var map = new Dictionary<object, (Type, string)>(ReferenceEqualityComparer.Instance);
            foreach (var assembly in EmulatorAssemblies())
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.OfType<Type>().ToArray(); }
                foreach (var type in types)
                {
                    if (type.ContainsGenericParameters) continue;
                    foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (field.FieldType.IsValueType || field.IsLiteral) continue;
                        object? value;
                        try { value = field.GetValue(null); }
                        catch (Exception) { continue; }
                        if (value is not null and not string) map.TryAdd(value, (type, field.Name));
                    }
                }
            }
            return _statics = map;
        }
    }

    static readonly Dictionary<Type, FieldInfo[]> FieldCache = [];

    /// <summary>
    /// Campos de instancia del tipo y de sus bases, en un orden fijo. Los marcados con [NonSerialized] (conexiones con
    /// el anfitrión: red, ficheros de impresión, grabaciones) no se guardan y al cargar quedan con su valor por defecto.
    /// </summary>
    static FieldInfo[] FieldsOf(Type type)
    {
        lock (FieldCache)
        {
            if (FieldCache.TryGetValue(type, out var cached)) return cached;
            var fields = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType)
                fields.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
#pragma warning disable SYSLIB0050 // [NonSerialized] sigue siendo la marca natural, aunque BinaryFormatter ya no exista
                    .Where(f => (f.Attributes & FieldAttributes.NotSerialized) == 0)
#pragma warning restore SYSLIB0050
                    .OrderBy(f => f.MetadataToken));
            return FieldCache[type] = [.. fields];
        }
    }

    static bool IsGeneric(Type type, Type definition) => type.IsGenericType && type.GetGenericTypeDefinition() == definition;

    static bool IsNullable(Type type) => IsGeneric(type, typeof(Nullable<>));

    /// <summary>Tipos que no pueden ir en una instantánea: recursos del sistema operativo o de otros hilos.</summary>
    static bool IsUnsupported(Type type) =>
        type.IsPointer || type.IsByRef || typeof(SafeHandle).IsAssignableFrom(type)
        || typeof(Stream).IsAssignableFrom(type) && !IsEmulatorAssembly(type.Assembly.GetName().Name) // los propios (de memoria) sí
        || typeof(Thread).IsAssignableFrom(type) || typeof(WaitHandle).IsAssignableFrom(type) || typeof(Timer).IsAssignableFrom(type)
        || typeof(Task).IsAssignableFrom(type) || typeof(MemberInfo).IsAssignableFrom(type) && !typeof(Type).IsAssignableFrom(type);

    static void Nothing() { }

    #region Escritura

    /// <summary>Escribe el grafo que cuelga de <paramref name="root"/>.</summary>
    public static void Write(Stream output, object root, ISnapshotResolver resolver) => new GraphWriter(resolver).Run(root, output);

    sealed class GraphWriter(ISnapshotResolver resolver)
    {
        readonly Dictionary<object, int> _ids = new(ReferenceEqualityComparer.Instance);
        readonly List<object> _objects = [];
        readonly List<Kind> _kinds = [];
        readonly Dictionary<Type, int> _typeIds = [];
        readonly List<Type> _types = [];
        readonly Dictionary<object, (Type Type, string Field)> _statics = Statics();
        readonly Dictionary<object, string> _externals = new(ReferenceEqualityComparer.Instance);
        readonly MemoryStream _payloadStream = new();
        BinaryWriter _payload = null!;
        string _where = "";

        public void Run(object root, Stream output)
        {
            _payload = new BinaryWriter(_payloadStream);
            int rootId = Id(root);
            for (int i = 0; i < _objects.Count; i++) WritePayload(i);
            _payload.Flush();

            // Las cabeceras de todos los objetos van delante para poder crearlos antes de rellenarlos
            var shells = new MemoryStream();
            var w = new BinaryWriter(shells);
            w.Write(_objects.Count);
            for (int i = 0; i < _objects.Count; i++) WriteShell(w, i);
            w.Flush();

            var o = new BinaryWriter(output);
            o.Write(Magic);
            o.Write(_types.Count);
            foreach (var t in _types) o.Write(t.AssemblyQualifiedName!);
            o.Write(rootId);
            o.Write(shells.Length);
            shells.Position = 0;
            shells.CopyTo(output);
            o.Write(_payloadStream.Length);
            _payloadStream.Position = 0;
            _payloadStream.CopyTo(output);
            o.Flush();
        }

        int TypeId(Type type)
        {
            if (_typeIds.TryGetValue(type, out int id)) return id;
            _typeIds[type] = id = _types.Count;
            _types.Add(type);
            return id;
        }

        /// <summary>
        /// El objeto está en un campo estático y el campo sigue apuntando a él (el mapa se toma una vez; un campo que
        /// se reasigna después, como una caché perezosa, cargaría otro objeto).
        /// </summary>
        bool IsCurrentStatic(object value)
        {
            if (!_statics.TryGetValue(value, out var s)) return false;
            try
            {
                var field = s.Type.GetField(s.Field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                return field != null && ReferenceEquals(field.GetValue(null), value);
            }
            catch (Exception) { return false; }
        }

        /// <summary>Identificador de un objeto (−1 = null u omitido); los nuevos se apuntan para escribirlos.</summary>
        int Id(object? value)
        {
            if (value is null) return -1;
            if (_ids.TryGetValue(value, out int id)) return id;
            var type = value.GetType();
            Kind kind;
            if (IsCurrentStatic(value)) kind = Kind.Static;
            else if (resolver.ExternalKey(value) is { } key)
            {
                kind = Kind.External;
                _externals[value] = key;
            }
            else if (value is Delegate d)
            {
                // Delegados hacia la interfaz: un Action vacío (los eventos programados no pueden quedar en null)
                bool foreign = d.GetInvocationList().Any(x => x.Target is { } t && IsForeign(t.GetType()) || IsForeign(x.Method.DeclaringType!));
                if (foreign)
                {
                    if (value is not Action) return -1;
                    kind = Kind.NoOpAction;
                }
                else kind = Kind.Delegate;
            }
            else if (IsForeign(type)) return -1;
            else if (value is string) kind = Kind.String;
            else if (value is Type) kind = Kind.Type;
            else if (value is Lock) kind = Kind.Lock;
            else if (type.IsArray)
            {
                if (type.GetArrayRank() != 1 || !type.IsSZArray) throw Unsupported(type);
                kind = Kind.Array;
            }
            else if (IsGeneric(type, typeof(Dictionary<,>))) kind = Kind.Dictionary;
            else if (IsGeneric(type, typeof(HashSet<>))) kind = Kind.HashSet;
            else if (IsUnsupported(type)) throw Unsupported(type);
            else kind = Kind.Object;

            id = _objects.Count;
            _ids[value] = id;
            _objects.Add(value);
            _kinds.Add(kind);
            // Los destinos de un delegado se apuntan ya: sus datos tienen que escribirse como los de los demás
            if (kind == Kind.Delegate)
                foreach (var single in ((Delegate)value).GetInvocationList()) Id(single.Target);
            return id;
        }

        InvalidOperationException Unsupported(Type type) =>
            new(T($"No se puede guardar el estado: {type.FullName} (en {_where}) no admite instantáneas."));

        void WriteShell(BinaryWriter w, int id)
        {
            object value = _objects[id];
            var kind = _kinds[id];
            w.Write((byte)kind);
            switch (kind)
            {
                case Kind.Object:
                case Kind.Lock:
                    w.Write(TypeId(value.GetType()));
                    break;
                case Kind.Array:
                    w.Write(TypeId(value.GetType().GetElementType()!));
                    w.Write(((Array)value).Length);
                    break;
                case Kind.String:
                    w.Write((string)value);
                    break;
                case Kind.Type:
                    w.Write(((Type)value).AssemblyQualifiedName!);
                    break;
                case Kind.External:
                    w.Write(_externals[value]);
                    break;
                case Kind.Static:
                    var (owner, field) = _statics[value];
                    w.Write(TypeId(owner));
                    w.Write(field);
                    break;
                case Kind.NoOpAction:
                    break;
                case Kind.Delegate:
                {
                    var d = (Delegate)value;
                    w.Write(TypeId(d.GetType()));
                    var list = d.GetInvocationList();
                    w.Write(list.Length);
                    foreach (var single in list)
                    {
                        w.Write(Id(single.Target));
                        w.Write(TypeId(single.Method.DeclaringType!));
                        w.Write(single.Method.MetadataToken);
                    }
                    break;
                }
                case Kind.Dictionary:
                case Kind.HashSet:
                {
                    w.Write(TypeId(value.GetType()));
                    object? comparer = value.GetType().GetProperty("Comparer")!.GetValue(value);
                    var comparerKind = ReferenceEquals(comparer, StringComparer.OrdinalIgnoreCase) ? ComparerKind.OrdinalIgnoreCase
                        : ReferenceEquals(comparer, StringComparer.Ordinal) ? ComparerKind.Ordinal
                        : ComparerKind.Default;
                    if (comparerKind == ComparerKind.Default && comparer != null && !IsDefaultComparer(comparer))
                        throw Unsupported(comparer.GetType());
                    w.Write((byte)comparerKind);
                    break;
                }
            }
        }

        static bool IsDefaultComparer(object comparer)
        {
            var type = comparer.GetType();
            // EqualityComparer<T>.Default (o el de cadenas no aleatorio que usa Dictionary por dentro)
            return type.Namespace == "System.Collections.Generic" || type.FullName!.StartsWith("System.Collections.Generic.", StringComparison.Ordinal)
                || type.Name.Contains("EqualityComparer", StringComparison.Ordinal) && type.Assembly == typeof(object).Assembly;
        }

        void WritePayload(int id)
        {
            object value = _objects[id];
            switch (_kinds[id])
            {
                case Kind.Object:
                    _where = value.GetType().Name;
                    if (value.GetType().IsValueType) WriteStructFields(value.GetType(), value);
                    else foreach (var field in FieldsOf(value.GetType())) WriteField(field, value);
                    break;
                case Kind.Array:
                    WriteArray((Array)value);
                    break;
                case Kind.Dictionary:
                {
                    var args = value.GetType().GetGenericArguments();
                    var dict = (System.Collections.IDictionary)value;
                    _payload.Write(dict.Count);
                    foreach (System.Collections.DictionaryEntry e in dict)
                    {
                        WriteValue(args[0], e.Key);
                        WriteValue(args[1], e.Value);
                    }
                    break;
                }
                case Kind.HashSet:
                {
                    var arg = value.GetType().GetGenericArguments()[0];
                    var items = ((System.Collections.IEnumerable)value).Cast<object?>().ToList();
                    _payload.Write(items.Count);
                    foreach (var item in items) WriteValue(arg, item);
                    break;
                }
            }
        }

        void WriteField(FieldInfo field, object owner)
        {
            string previous = _where;
            _where = $"{field.DeclaringType!.Name}.{field.Name}";
            WriteValue(field.FieldType, field.GetValue(owner));
            _where = previous;
        }

        void WriteStructFields(Type type, object boxed)
        {
            foreach (var field in FieldsOf(type)) WriteField(field, boxed);
        }

        void WriteArray(Array array)
        {
            var element = array.GetType().GetElementType()!;
            if (element.IsPrimitive)
            {
                int bytes = Buffer.ByteLength(array);
                var span = MemoryMarshal.CreateReadOnlySpan(ref MemoryMarshal.GetArrayDataReference(array), bytes);
                _payload.Write(span);
                return;
            }
            for (int i = 0; i < array.Length; i++) WriteValue(element, array.GetValue(i));
        }

        void WriteValue(Type declared, object? value)
        {
            if (declared.IsEnum) declared = Enum.GetUnderlyingType(declared);
            if (declared.IsPrimitive)
            {
                WritePrimitive(declared, value!);
                return;
            }
            if (declared.IsValueType)
            {
                if (IsNullable(declared))
                {
                    _payload.Write(value != null);
                    if (value != null) WriteValue(declared.GetGenericArguments()[0], value);
                    return;
                }
                if (declared == typeof(decimal))
                {
                    _payload.Write((decimal)value!);
                    return;
                }
                if (IsUnsupported(declared)) throw Unsupported(declared);
                WriteStructFields(declared, value!);
                return;
            }
            _payload.Write(Id(value));
        }

        void WritePrimitive(Type type, object value)
        {
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Boolean: _payload.Write((bool)value); break;
                case TypeCode.Char: _payload.Write((ushort)(char)value); break;
                case TypeCode.SByte: _payload.Write(Convert.ToSByte(value)); break;
                case TypeCode.Byte: _payload.Write(Convert.ToByte(value)); break;
                case TypeCode.Int16: _payload.Write(Convert.ToInt16(value)); break;
                case TypeCode.UInt16: _payload.Write(Convert.ToUInt16(value)); break;
                case TypeCode.Int32: _payload.Write(Convert.ToInt32(value)); break;
                case TypeCode.UInt32: _payload.Write(Convert.ToUInt32(value)); break;
                case TypeCode.Int64: _payload.Write(Convert.ToInt64(value)); break;
                case TypeCode.UInt64: _payload.Write(Convert.ToUInt64(value)); break;
                case TypeCode.Single: _payload.Write((float)value); break;
                case TypeCode.Double: _payload.Write((double)value); break;
                default:
                    if (type == typeof(IntPtr) || type == typeof(UIntPtr))
                    {
                        long raw = type == typeof(IntPtr) ? (long)(IntPtr)value : (long)(ulong)(UIntPtr)value;
                        if (raw != 0) throw Unsupported(type); // un puntero nativo no vale en otro proceso
                        _payload.Write(0L);
                        break;
                    }
                    throw Unsupported(type);
            }
        }
    }

    #endregion

    #region Lectura

    /// <summary>Lee un grafo escrito con <see cref="Write"/> y devuelve su raíz.</summary>
    public static object Read(Stream input, ISnapshotResolver resolver) => new GraphReader(resolver).Run(input);

    sealed class GraphReader(ISnapshotResolver resolver)
    {
        object?[] _objects = [];
        Type[] _types = [];
        BinaryReader _payload = null!;
        readonly List<Action> _rebuilds = [];

        public object Run(Stream input)
        {
            var r = new BinaryReader(input);
            if (r.ReadInt32() != Magic) throw new InvalidDataException(T("No es una instantánea de MS-DOS Memories."));
            _types = new Type[r.ReadInt32()];
            for (int i = 0; i < _types.Length; i++)
            {
                string name = r.ReadString();
                _types[i] = Type.GetType(name) ?? throw new InvalidDataException(T($"La instantánea usa un tipo que ya no existe: {name}"));
            }
            int rootId = r.ReadInt32();
            long shellLength = r.ReadInt64();
            var shells = new BinaryReader(new MemoryStream(r.ReadBytes(checked((int)shellLength))));
            long payloadLength = r.ReadInt64();
            var payloadBytes = new byte[payloadLength];
            input.ReadExactly(payloadBytes);
            _payload = new BinaryReader(new MemoryStream(payloadBytes));

            int count = shells.ReadInt32();
            _objects = new object?[count];
            var kinds = new Kind[count];
            var delegates = new List<(int Id, Type Type, (int Target, Type Owner, int Token)[] Calls)>();
            var dictionaries = new List<int>();
            for (int id = 0; id < count; id++)
            {
                var kind = kinds[id] = (Kind)shells.ReadByte();
                switch (kind)
                {
                    case Kind.Object:
                        _objects[id] = RuntimeHelpers.GetUninitializedObject(_types[shells.ReadInt32()]);
                        break;
                    case Kind.Lock:
                        shells.ReadInt32();
#pragma warning disable CS9216 // se guarda como objeto en la tabla; quien lo usa lo tiene declarado como Lock
                        _objects[id] = new Lock();
#pragma warning restore CS9216
                        break;
                    case Kind.Array:
                    {
                        var element = _types[shells.ReadInt32()];
                        _objects[id] = Array.CreateInstance(element, shells.ReadInt32());
                        break;
                    }
                    case Kind.String:
                        _objects[id] = shells.ReadString();
                        break;
                    case Kind.Type:
                        _objects[id] = Type.GetType(shells.ReadString(), throwOnError: true);
                        break;
                    case Kind.External:
                    {
                        string key = shells.ReadString();
                        _objects[id] = resolver.Resolve(key);
                        break;
                    }
                    case Kind.Static:
                    {
                        var owner = _types[shells.ReadInt32()];
                        string name = shells.ReadString();
                        var field = owner.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                            ?? throw new InvalidDataException(T($"Falta el campo estático {owner.Name}.{name}"));
                        _objects[id] = field.GetValue(null);
                        break;
                    }
                    case Kind.NoOpAction:
                        _objects[id] = (Action)Nothing;
                        break;
                    case Kind.Delegate:
                    {
                        var type = _types[shells.ReadInt32()];
                        var calls = new (int, Type, int)[shells.ReadInt32()];
                        for (int i = 0; i < calls.Length; i++) calls[i] = (shells.ReadInt32(), _types[shells.ReadInt32()], shells.ReadInt32());
                        delegates.Add((id, type, calls));
                        break;
                    }
                    case Kind.Dictionary:
                    case Kind.HashSet:
                    {
                        var type = _types[shells.ReadInt32()];
                        var comparerKind = (ComparerKind)shells.ReadByte();
                        object? comparer = comparerKind switch
                        {
                            ComparerKind.Ordinal => StringComparer.Ordinal,
                            ComparerKind.OrdinalIgnoreCase => StringComparer.OrdinalIgnoreCase,
                            _ => null,
                        };
                        var keyType = type.GetGenericArguments()[0];
                        var comparerType = typeof(IEqualityComparer<>).MakeGenericType(keyType);
                        _objects[id] = comparer is null
                            ? Activator.CreateInstance(type)
                            : type.GetConstructor([comparerType])!.Invoke([comparer]);
                        dictionaries.Add(id);
                        break;
                    }
                }
            }

            // Delegados: sus destinos ya existen (aunque aún estén vacíos)
            foreach (var (id, type, calls) in delegates)
            {
                Delegate? combined = null;
                foreach (var (target, owner, token) in calls)
                {
                    var method = (MethodInfo)(owner.Module.ResolveMethod(token, owner.IsGenericType ? owner.GetGenericArguments() : null, null)
                        ?? throw new InvalidDataException(T($"Falta un método de {owner.Name}")));
                    object? targetObject = target < 0 ? null : _objects[target];
                    var single = method.IsStatic && targetObject is null
                        ? Delegate.CreateDelegate(type, method)
                        : Delegate.CreateDelegate(type, targetObject, method);
                    combined = Delegate.Combine(combined, single);
                }
                _objects[id] = combined;
            }

            for (int id = 0; id < count; id++) ReadPayload(id, kinds[id]);
            foreach (var rebuild in _rebuilds) rebuild();
            return _objects[rootId] ?? throw new InvalidDataException(T("La instantánea no tiene raíz."));
        }

        void ReadPayload(int id, Kind kind)
        {
            object? value = _objects[id];
            switch (kind)
            {
                case Kind.Object:
                {
                    var type = value!.GetType();
                    if (type.IsValueType) ReadStructFieldsInto(type, value);
                    else foreach (var field in FieldsOf(type)) field.SetValue(value, ReadValue(field.FieldType));
                    break;
                }
                case Kind.Array:
                    ReadArray((Array)value!);
                    break;
                case Kind.Dictionary:
                {
                    var args = value!.GetType().GetGenericArguments();
                    int n = _payload.ReadInt32();
                    var pairs = new List<(object? Key, object? Value)>(n);
                    for (int i = 0; i < n; i++) pairs.Add((ReadValue(args[0]), ReadValue(args[1])));
                    var dict = (System.Collections.IDictionary)value;
                    // Al final: las claves pueden ser objetos que aún no se han rellenado
                    _rebuilds.Add(() => { foreach (var (k, v) in pairs) dict[k!] = v; });
                    break;
                }
                case Kind.HashSet:
                {
                    var arg = value!.GetType().GetGenericArguments()[0];
                    int n = _payload.ReadInt32();
                    var items = new List<object?>(n);
                    for (int i = 0; i < n; i++) items.Add(ReadValue(arg));
                    var add = value.GetType().GetMethod("Add")!;
                    _rebuilds.Add(() => { foreach (var item in items) add.Invoke(value, [item]); });
                    break;
                }
            }
        }

        void ReadStructFieldsInto(Type type, object boxed)
        {
            foreach (var field in FieldsOf(type)) field.SetValue(boxed, ReadValue(field.FieldType));
        }

        void ReadArray(Array array)
        {
            var element = array.GetType().GetElementType()!;
            if (element.IsPrimitive)
            {
                int bytes = Buffer.ByteLength(array);
                var span = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetArrayDataReference(array), bytes);
                _payload.BaseStream.ReadExactly(span);
                return;
            }
            for (int i = 0; i < array.Length; i++) array.SetValue(ReadValue(element), i);
        }

        object? ReadValue(Type declared)
        {
            var type = declared.IsEnum ? Enum.GetUnderlyingType(declared) : declared;
            if (type.IsPrimitive)
            {
                object primitive = ReadPrimitive(type);
                return declared.IsEnum ? Enum.ToObject(declared, primitive) : primitive;
            }
            if (type.IsValueType)
            {
                if (IsNullable(type))
                    return _payload.ReadBoolean() ? ReadValue(type.GetGenericArguments()[0]) : null;
                if (type == typeof(decimal)) return _payload.ReadDecimal();
                object boxed = RuntimeHelpers.GetUninitializedObject(type);
                ReadStructFieldsInto(type, boxed);
                return boxed;
            }
            int id = _payload.ReadInt32();
            return id < 0 ? null : _objects[id];
        }

        object ReadPrimitive(Type type) => Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean => _payload.ReadBoolean(),
            TypeCode.Char => (char)_payload.ReadUInt16(),
            TypeCode.SByte => _payload.ReadSByte(),
            TypeCode.Byte => _payload.ReadByte(),
            TypeCode.Int16 => _payload.ReadInt16(),
            TypeCode.UInt16 => _payload.ReadUInt16(),
            TypeCode.Int32 => _payload.ReadInt32(),
            TypeCode.UInt32 => _payload.ReadUInt32(),
            TypeCode.Int64 => _payload.ReadInt64(),
            TypeCode.UInt64 => _payload.ReadUInt64(),
            TypeCode.Single => _payload.ReadSingle(),
            TypeCode.Double => _payload.ReadDouble(),
            _ when type == typeof(IntPtr) => (IntPtr)_payload.ReadInt64(),
            _ when type == typeof(UIntPtr) => (UIntPtr)(ulong)_payload.ReadInt64(),
            _ => throw new InvalidDataException(T($"Tipo primitivo desconocido: {type}")),
        };
    }

    #endregion
}
