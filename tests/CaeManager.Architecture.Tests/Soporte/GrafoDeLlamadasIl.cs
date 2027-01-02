using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace CaeManager.Architecture.Tests.Soporte;

/// <summary>
/// Grafo de referencias entre métodos leído del IL compilado, para preguntar si un método <b>alcanza</b> a
/// otro (lo referencia directa o transitivamente en su cuerpo), no solo si su clase depende del tipo en el
/// constructor. Mide alcanzabilidad por referencia, no ejecución: no sabe si la llamada corre, en qué rama, ni a
/// qué sobrescritura de un método con cuerpo se despacha.
///
/// <para>
/// <b>Qué cuenta como arista.</b> Toda referencia a un método en el cuerpo IL: <c>call</c>,
/// <c>callvirt</c>, <c>newobj</c>, <c>ldftn</c>/<c>ldvirtftn</c> (lambdas y funciones locales
/// pasadas como delegado: una comprobación dentro de una transacción con callback sigue
/// contando) y <c>ldtoken</c> de un método. Es una arista de <b>referencia</b>, no de ejecución: crear el
/// delegado cuenta aunque nadie lo invoque, así que quien mida «llama» obtiene «alcanzable» (un falso
/// «llama» posible; ver <c>LlamadaAlAlcanceDeCarteraEnLecturaTests</c>). Un método <c>async</c> o iterador compila a una
/// máquina de estados cuyo cuerpo real es <c>MoveNext</c>; el método original solo la arranca, así
/// que la arista hacia <c>MoveNext</c> se añade a partir de su <see cref="StateMachineAttribute"/>.
/// </para>
///
/// <para>
/// <b>Despacho por interfaz o método abstracto.</b> Un <c>callvirt</c> a un método sin cuerpo
/// (de interfaz o abstracto) cuenta en <c>QueAlcanzan</c> como «llama» solo si <b>todas</b> sus implementaciones en los
/// ensamblados analizados llaman, y hay al menos una. Con «alguna» bastaría con que un servicio
/// cualquiera tuviera una implementación que consultara el objetivo para que todos sus
/// consumidores pasaran por comprobados. Las implementaciones fuera de los ensamblados analizados
/// (dobles de prueba, bibliotecas) no se ven.
/// </para>
///
/// <para>
/// <b>Lo que no ve.</b> Las sobrescrituras de un método <i>con</i> cuerpo: un <c>callvirt</c> a un método
/// base que alcanza el objetivo cuenta como alcance aunque en ejecución se despache a una sobrescritura que no
/// lo alcanza (solo los métodos sin cuerpo consideran sus implementaciones). Una petición enviada por <c>IMediator.Send</c>: el destino depende del
/// tipo del objeto en tiempo de ejecución y el IL solo nombra <c>ISender.Send&lt;T&gt;</c>. Tampoco
/// una llamada por reflexión ni por un delegado recibido desde fuera del ensamblado analizado. Un
/// handler que delega así no figura como «llama» y tiene que declararse con su motivo. Un tipo
/// que no carga hace fallar la construcción del grafo; una referencia que no se resuelve queda en
/// <see cref="Irresolubles"/> para que quien lo usa decida cuántas tolera.
/// </para>
/// </summary>
internal sealed class GrafoDeLlamadasIl
{
    private const BindingFlags Declarados =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesPorValor = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(OpCode))
        .Select(f => (OpCode)f.GetValue(null)!)
        .GroupBy(o => o.Value)
        .ToDictionary(g => g.Key, g => g.First());

    private readonly HashSet<Module> _modulos;
    private readonly Dictionary<ClaveMetodo, List<ClaveMetodo>> _llamadas = new();
    private readonly Dictionary<ClaveMetodo, List<ClaveMetodo>> _implementaciones = new();
    private readonly HashSet<ClaveMetodo> _sinCuerpo = new();

    public GrafoDeLlamadasIl(IEnumerable<Assembly> ensamblados)
    {
        var lista = ensamblados.Distinct().ToList();
        _modulos = lista.SelectMany(a => a.GetModules()).ToHashSet();

        foreach (var tipo in lista.SelectMany(TiposSinPerderNinguno))
        {
            foreach (var metodo in tipo.GetMethods(Declarados).Cast<MethodBase>().Concat(tipo.GetConstructors(Declarados)))
            {
                var clave = ClaveMetodo.De(metodo);
                if (metodo.IsAbstract || metodo.GetMethodBody() is null)
                    _sinCuerpo.Add(clave);

                _llamadas[clave] = ReferenciasDelCuerpo(metodo);
            }

            if (tipo is { IsClass: true, IsAbstract: false })
                RegistrarImplementaciones(tipo);
        }
    }

    /// <summary>
    /// Métodos analizados que alcanzan alguno de <paramref name="objetivos"/>: el menor punto fijo de
    /// «es objetivo, o su cuerpo referencia a uno que alcanza, o no tiene cuerpo y todas sus
    /// implementaciones alcanzan». Un método de <paramref name="cortes"/> no cuenta nunca como que alcanza, aunque lo haga:
    /// sirve para preguntar «alcanza el objetivo por un camino que no pase por estos métodos» (por ejemplo, una extensión
    /// que ya aplica un recorte antes de llamar al objetivo).
    /// </summary>
    public HashSet<ClaveMetodo> QueAlcanzan(IReadOnlyCollection<MethodBase> objetivos, IReadOnlyCollection<MethodBase>? cortes = null) =>
        Calcular(objetivos, cortes, exigirTodas: true);

    /// <summary>
    /// Para detectar operaciones que requieren autorización basta con que una implementación pueda realizarlas.
    /// Para comprobar que siempre se aplica una guarda se debe usar <see cref="QueAlcanzan"/>.
    /// </summary>
    public HashSet<ClaveMetodo> QuePuedenAlcanzar(IReadOnlyCollection<MethodBase> objetivos) =>
        Calcular(objetivos, null, exigirTodas: false);

    private HashSet<ClaveMetodo> Calcular(IReadOnlyCollection<MethodBase> objetivos,
        IReadOnlyCollection<MethodBase>? cortes, bool exigirTodas)
    {
        var alcanzan = objetivos.Select(ClaveMetodo.De).ToHashSet();
        var cortados = cortes?.Select(ClaveMetodo.De).ToHashSet() ?? [];
        bool crecio;
        do
        {
            crecio = false;
            foreach (var (metodo, referencias) in _llamadas)
            {
                if (alcanzan.Contains(metodo) || cortados.Contains(metodo)) continue;

                // Sin implementaciones, All sería verdadero por vacío: una interfaz que nadie implementa
                // en los ensamblados analizados no garantiza nada (control en los tests del grafo).
                var impls = _sinCuerpo.Contains(metodo) ? _implementaciones.GetValueOrDefault(metodo) ?? [] : null;
                var llega = impls is not null
                    ? impls.Count > 0 && (exigirTodas ? impls.All(alcanzan.Contains) : impls.Any(alcanzan.Contains))
                    : referencias.Any(alcanzan.Contains);

                if (!llega) continue;
                alcanzan.Add(metodo);
                crecio = true;
            }
        } while (crecio);

        return alcanzan;
    }

    /// <summary>
    /// Métodos analizados cuyo propio cuerpo IL referencia <paramref name="objetivo"/>: los llamantes directos, sin
    /// transitividad ni despacho por interfaz. Un <c>async</c>, una lambda o una función local aparecen como su
    /// <c>MoveNext</c> o su método generado, en un tipo anidado del que lo escribió.
    /// </summary>
    public IReadOnlyList<MethodBase> QueReferencian(MethodBase objetivo)
    {
        var clave = ClaveMetodo.De(objetivo);
        return _llamadas
            .Where(par => par.Value.Contains(clave))
            .Select(par => par.Key.Modulo.ResolveMethod(par.Key.Token)!)
            .ToList();
    }

    /// <summary>
    /// Un camino de <paramref name="desde"/> hasta uno de <paramref name="objetivos"/> que solo pasa por
    /// métodos de <paramref name="alcanzan"/>, legible (<c>Tipo.Método</c>), para que quien revise una
    /// clasificación vea por dónde llega la llamada; vacío si no llega.
    /// </summary>
    public IReadOnlyList<string> Camino(
        MethodBase desde, IReadOnlyCollection<MethodBase> objetivos, IReadOnlySet<ClaveMetodo> alcanzan)
    {
        var finales = objetivos.Select(ClaveMetodo.De).ToHashSet();
        var origen = ClaveMetodo.De(desde);
        if (!alcanzan.Contains(origen)) return [];

        var previo = new Dictionary<ClaveMetodo, ClaveMetodo?> { [origen] = null };
        var cola = new Queue<ClaveMetodo>([origen]);
        while (cola.Count > 0)
        {
            var actual = cola.Dequeue();
            if (finales.Contains(actual))
            {
                var camino = new List<string>();
                for (ClaveMetodo? paso = actual; paso is { } p; paso = previo[p])
                    camino.Add(Nombre(p));
                camino.Reverse();
                return camino;
            }

            var siguientes = _sinCuerpo.Contains(actual)
                ? _implementaciones.GetValueOrDefault(actual) ?? []
                : _llamadas.GetValueOrDefault(actual) ?? [];
            foreach (var siguiente in siguientes.Where(alcanzan.Contains))
            {
                if (previo.TryAdd(siguiente, actual))
                    cola.Enqueue(siguiente);
            }
        }

        return [];
    }

    private string Nombre(ClaveMetodo clave)
    {
        try
        {
            var metodo = clave.Modulo.ResolveMethod(clave.Token);
            return $"{metodo?.DeclaringType?.Name}.{metodo?.Name}";
        }
        catch (ArgumentException)
        {
            return $"0x{clave.Token:X8}";
        }
    }

    private void RegistrarImplementaciones(Type clase)
    {
        foreach (var interfaz in clase.GetInterfaces().Where(i => _modulos.Contains(i.Module)))
        {
            InterfaceMapping mapa;
            try
            {
                mapa = clase.GetInterfaceMap(interfaz);
            }
            catch (ArgumentException)
            {
                continue;
            }

            for (var i = 0; i < mapa.InterfaceMethods.Length; i++)
                Anadir(ClaveMetodo.De(mapa.InterfaceMethods[i]), ClaveMetodo.De(mapa.TargetMethods[i]));
        }

        foreach (var metodo in clase.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (!metodo.IsVirtual) continue;
            var basico = metodo.GetBaseDefinition();
            if (basico != metodo && basico.IsAbstract && _modulos.Contains(basico.Module))
                Anadir(ClaveMetodo.De(basico), ClaveMetodo.De(metodo));
        }

        void Anadir(ClaveMetodo declarado, ClaveMetodo implementacion)
        {
            if (declarado == implementacion) return;
            if (!_implementaciones.TryGetValue(declarado, out var lista))
                _implementaciones[declarado] = lista = [];
            if (!lista.Contains(implementacion))
                lista.Add(implementacion);
        }
    }

    /// <summary>
    /// Referencias a métodos que no se pudieron resolver, como <c>Tipo.Método -> 0xTOKEN (excepción)</c>.
    /// Una arista perdida puede esconder una llamada (falso «no llama», que se ve en rojo) o, a través
    /// de una interfaz, una implementación que no llama (falso «llama», que no se ve): quien usa el
    /// grafo decide cuántas tolera y en qué ensamblados.
    /// </summary>
    public IReadOnlyList<(Module Modulo, string Detalle)> Irresolubles => _irresolubles;

    private readonly List<(Module Modulo, string Detalle)> _irresolubles = new();

    /// <summary>
    /// A diferencia de <see cref="ReflexionArquitecturaHelper.TiposDe"/>, que se queda con los tipos que
    /// cargan, aquí un tipo que no carga es una implementación o un llamador que el grafo no vería: falla.
    /// </summary>
    private static Type[] TiposSinPerderNinguno(Assembly ensamblado)
    {
        try
        {
            return ensamblado.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            var causas = e.LoaderExceptions.Where(x => x is not null).Select(x => x!.Message).Distinct().Take(5);
            throw new InvalidOperationException(
                $"{ensamblado.GetName().Name}: {e.Types.Count(t => t is null)} tipos no cargan y el grafo de llamadas " +
                $"quedaría incompleto sin avisar. Causas: {string.Join(" | ", causas)}", e);
        }
    }

    private List<ClaveMetodo> ReferenciasDelCuerpo(MethodBase metodo)
    {
        var resultado = new List<ClaveMetodo>();

        // async / iterador / iterador async: el cuerpo real vive en MoveNext de la máquina de estados.
        foreach (var atributo in metodo.GetCustomAttributes<StateMachineAttribute>(inherit: false))
        {
            var moveNext = atributo.StateMachineType.GetMethod("MoveNext", Declarados);
            if (moveNext is not null)
                resultado.Add(ClaveMetodo.De(moveNext));
        }

        byte[]? il;
        try
        {
            il = metodo.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception e) when (e is InvalidOperationException or BadImageFormatException or NotSupportedException)
        {
            _irresolubles.Add((metodo.Module, $"{metodo.DeclaringType?.FullName}.{metodo.Name}: cuerpo ilegible ({e.GetType().Name})"));
            return resultado;
        }

        if (il is null) return resultado;

        var argumentosDeTipo = metodo.DeclaringType is { IsGenericType: true } declarante ? declarante.GetGenericArguments() : null;
        var argumentosDeMetodo = metodo.IsGenericMethod ? metodo.GetGenericArguments() : null;

        var i = 0;
        while (i < il.Length)
        {
            short valor = il[i++];
            if (valor == 0xFE)
                valor = unchecked((short)(0xFE00 | il[i++]));

            if (!OpCodesPorValor.TryGetValue(valor, out var opcode))
                throw new InvalidOperationException(
                    $"Opcode IL desconocido 0x{valor:X} en {metodo.DeclaringType?.FullName}.{metodo.Name}: el lector se ha desalineado");

            if (opcode.OperandType is OperandType.InlineMethod or OperandType.InlineTok)
            {
                var token = BitConverter.ToInt32(il, i);
                MemberInfo? miembro = null;
                try
                {
                    miembro = metodo.Module.ResolveMember(token, argumentosDeTipo, argumentosDeMetodo);
                }
                catch (Exception e) when (e is ArgumentException or BadImageFormatException or TypeLoadException
                                              or FileNotFoundException or MissingMemberException)
                {
                    _irresolubles.Add((metodo.Module,
                        $"{metodo.DeclaringType?.FullName}.{metodo.Name} -> 0x{token:X8} ({e.GetType().Name})"));
                }

                if (miembro is MethodBase referenciado)
                    resultado.Add(ClaveMetodo.De(referenciado));
            }

            i += opcode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4,
            };
        }

        return resultado;
    }
}

/// <summary>
/// Identidad de un método independiente de la instanciación genérica: el módulo y el token de su
/// definición. <c>List&lt;int&gt;.Add</c> y <c>List&lt;string&gt;.Add</c> son el mismo nodo.
/// </summary>
internal readonly record struct ClaveMetodo(Module Modulo, int Token)
{
    public static ClaveMetodo De(MethodBase metodo) => new(metodo.Module, metodo.MetadataToken);
}
