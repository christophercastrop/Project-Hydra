using System.Text.RegularExpressions;

namespace CaeManager.Application.AsistenteIa.Preparacion;

/// <summary>Qué clase de identificador sustituye un marcador.</summary>
public enum TipoIdentificadorEnmascarado
{
    /// <summary>DNI o NIE de una persona, con o sin letra, válido o no.</summary>
    DocumentoPersona,

    /// <summary>Pasaporte o número de soporte de TIE.</summary>
    Pasaporte,

    /// <summary>CIF / NIF de persona jurídica.</summary>
    NifEmpresa,

    /// <summary>Dirección de correo electrónico.</summary>
    Correo,

    /// <summary>Número de teléfono.</summary>
    Telefono,
}

/// <summary>
/// Un identificador retirado del texto. <see cref="ValorOriginal"/> es el tramo tal
/// como se escribió, para devolverlo al texto; <see cref="ValorNormalizado"/> es el
/// que consumen las validaciones y los Commands (sin espacios, guiones ni puntos, en
/// mayúsculas, y el DNI de siete dígitos completado con el cero).
/// </summary>
public sealed record IdentificadorEnmascarado(
    string Marcador,
    string ValorOriginal,
    string ValorNormalizado,
    TipoIdentificadorEnmascarado Tipo);

/// <summary>Resultado del enmascarado: el texto que puede salir de TALVEG y la tabla para deshacerlo.</summary>
public sealed record TextoEnmascarado(string Texto, IReadOnlyList<IdentificadorEnmascarado> Identificadores)
{
    /// <summary>El identificador que corresponde a un marcador, o <c>null</c> si el marcador no es de esta tabla.</summary>
    public IdentificadorEnmascarado? Buscar(string marcador) =>
        Identificadores.FirstOrDefault(i => i.Marcador == marcador);

    /// <summary>
    /// Devuelve a un texto los valores originales de sus marcadores. Solo sustituye
    /// marcadores de esta tabla: un marcador que el modelo se invente se queda como
    /// está, y así se ve.
    /// </summary>
    public string Restaurar(string texto) =>
        Identificadores.Aggregate(texto, (acumulado, i) => acumulado.Replace(i.Marcador, i.ValorOriginal, StringComparison.Ordinal));
}

/// <summary>
/// Paso 1 del asistente de flujos: los identificadores personales y fiscales no
/// salen de TALVEG. DNI, NIE, pasaporte, CIF, correos y teléfonos se sustituyen por
/// marcadores (<c>[DOC_1]</c>, <c>[CIF_1]</c>, <c>[CORREO_1]</c>, <c>[TEL_1]</c>) antes
/// de que el texto viaje al proveedor de IA, y se restauran al volver. El teléfono
/// cubre los nueve dígitos españoles que empiezan por 6, 7, 8 o 9, seguidos, en sus
/// agrupaciones habituales o con el prefijo provincial entre paréntesis, y los números
/// con prefijo internacional (<c>+</c> o <c>00</c>); una cifra de otra forma no se toca.
/// <para>
/// Medido con el proveedor (propuesta del asistente, § 4.3.5): con marcadores la
/// selección acierta igual que en claro. Lo que <b>no</b> se enmascara, a propósito:
/// el Centro y el Cliente empresarial, porque son justo lo que hay que casar contra el
/// catálogo —enmascarados, el modelo se abstiene; si el nombre de un Centro lleva un teléfono,
/// ese tramo sí se enmascara, en la orden y en la opción con el mismo marcador—, y las fechas, que son el dato que se
/// extrae. Los nombres de persona tampoco: el flujo los resuelve contra la base.
/// </para>
/// <para>
/// Enmascara el documento aunque su letra de control no cuadre: un DNI mal tecleado
/// sigue siendo el DNI de alguien. La validez la juzga
/// <see cref="ValidacionesDeterministasOrden"/>, no esta clase.
/// </para>
/// <para>
/// Esto reduce el dato personal que sale, pero no lo elimina —la orden sigue siendo
/// texto libre escrito por una persona— y no sustituye al régimen de subencargados.
/// </para>
/// </summary>
public static partial class EnmascaradorIdentificadores
{
    public static TextoEnmascarado Enmascarar(string? texto)
    {
        var tabla = new TablaMarcadores([]);
        return new TextoEnmascarado(tabla.Aplicar(texto), tabla.Identificadores);
    }

    // El primer enmascarado ya desactivó los marcadores literales del remitente.
    // Al sustituir un nombre de campo puede quedar separado un identificador nuevo.
    internal static TextoEnmascarado NeutralizarCampos(TextoEnmascarado previo, IEnumerable<string> campos)
    {
        var texto = NeutralizadorTextoExterno.Neutralizar(previo.Texto, campos);
        if (texto == previo.Texto)
            return previo;

        var tabla = new TablaMarcadores(previo.Identificadores);
        var salida = tabla.AplicarConMarcadoresValidados(texto);
        return new TextoEnmascarado(salida, [.. previo.Identificadores, .. tabla.Identificadores]);
    }

    /// <summary>
    /// Enmascara varios textos con la tabla de marcadores de uno ya enmascarado: el
    /// mismo valor recibe el mismo marcador en todos, y uno nuevo recibe el siguiente
    /// número libre. Sirve para que el nombre de un candidato que lleva un teléfono
    /// siga casando con la orden que lo nombra, sin que el teléfono salga en claro.
    /// Los identificadores nuevos no se añaden a la tabla de <paramref name="referencia"/>:
    /// pertenecen a los candidatos, no a lo que escribió quien da la orden.
    /// </summary>
    public static IReadOnlyList<string> EnmascararConTablaDe(TextoEnmascarado referencia, IReadOnlyList<string> textos)
    {
        var tabla = new TablaMarcadores(referencia.Identificadores);
        return textos.Select(t => tabla.Aplicar(t)).ToList();
    }

    /// <summary>
    /// Enmascara un texto de <see cref="TextoPlanoDeCorreoEntrante.ConCosturas"/>, donde cada costura es una
    /// etiqueta que pudo separar dos palabras («612345678|Juan») o partir una («612|345|678»). El texto se
    /// lee de las formas de <see cref="Lectura"/> y se oculta <b>todo</b> lo que se reconozca en
    /// cualquiera de ellas o directamente entre costuras. El resultado ya no lleva costuras.
    /// <para>
    /// La tabla continúa la de <paramref name="previo"/>: el mismo valor conserva su marcador en todos los
    /// textos de una salida y uno nuevo recibe el siguiente número libre. <paramref name="otrosTramos"/> busca,
    /// en lo que esta clase no reconoció, lo que se oculta con <paramref name="sinMarcador"/>.
    /// Si el texto está cortado, <paramref name="margenFinal"/> reserva caracteres de contexto
    /// para reconocer identificadores y la salida termina en una palabra completa.
    /// </para>
    /// </summary>
    public static TextoEnmascarado EnmascararConCosturas(
        TextoEnmascarado previo,
        string texto,
        Func<string, IEnumerable<(int Inicio, int Longitud)>> otrosTramos,
        string sinMarcador,
        int margenFinal = 0)
    {
        texto = DesactivarMarcadores(texto);
        var limite = FinDeSalida(texto, margenFinal);
        var lecturas = Enum.GetValues<Lectura>().Select(l => Leer(texto, l)).ToList();
        var salida = lecturas[(int)Lectura.Unida];
        if (texto.Contains(TextoPlanoDeCorreoEntrante.CosturaDeBloque))
            lecturas.Add(Leer(texto.Replace(TextoPlanoDeCorreoEntrante.CosturaDeBloque,
                TextoPlanoDeCorreoEntrante.CosturaDeEtiqueta), Lectura.Unida));

        var hallazgos = lecturas
            .DistinctBy(v => v.Texto)
            .SelectMany(v => Hallazgos(v, otrosTramos))
            .Concat(IdentificadoresEntreCosturas(texto))
            .ToList();
        hallazgos = SinPalabrasPegadas(texto, hallazgos).OrderBy(h => h.Inicio).ToList();

        var tabla = new TablaMarcadores(previo.Identificadores);
        var resultado = new System.Text.StringBuilder(salida.Texto.Length);
        var cursor = 0;
        for (var i = 0; i < hallazgos.Count && hallazgos[i].Inicio < limite;)
        {
            // Los que se solapan se ocultan juntos: quedarse con uno dejaría a la vista el resto del otro.
            var (inicio, fin, mejor) = (hallazgos[i].Inicio, hallazgos[i].Fin, hallazgos[i]);
            for (i++; i < hallazgos.Count && hallazgos[i].Inicio < fin; i++)
            {
                fin = Math.Max(fin, hallazgos[i].Fin);
                if (hallazgos[i].Peso > mejor.Peso)
                    mejor = hallazgos[i];
            }

            for (; cursor < salida.Texto.Length && salida.Origen[cursor] < inicio; cursor++)
                resultado.Append(salida.Texto[cursor]);
            if (fin > limite)
            {
                limite = inicio;
                break;
            }
            resultado.Append(mejor.Tipo is { } tipo ? tabla.MarcadorDe(mejor.Valor, tipo) : sinMarcador);
            while (cursor < salida.Texto.Length && salida.Origen[cursor] < fin)
                cursor++;
        }

        for (; cursor < salida.Texto.Length && salida.Origen[cursor] < limite; cursor++)
            resultado.Append(salida.Texto[cursor]);
        return new TextoEnmascarado(resultado.ToString(), [.. previo.Identificadores, .. tabla.Identificadores]);
    }

    private static int FinDeSalida(string texto, int margen)
    {
        var fin = texto.Length;
        if (margen <= 0)
            return fin;

        // El margen se mide desde el corte original, sin contar etiquetas ni sustituir valores por marcadores.
        while (fin > 0 && margen > 0)
            if (!TextoPlanoDeCorreoEntrante.EsCostura(texto[--fin]))
                margen--;
        while (fin > 0 && !char.IsWhiteSpace(texto[fin - 1]))
            fin--;
        return fin;
    }

    /// <summary>Qué se supone que hacía cada etiqueta al leer un texto con costuras.</summary>
    private enum Lectura
    {
        /// <summary>La etiqueta partía una palabra; la que venía escrita como texto, separaba dos. Es la que sale.</summary>
        Unida,

        /// <summary>Al revés que <see cref="Unida"/>.</summary>
        Separada,

        /// <summary>Partía un número si está entre dos cifras, y separaba en los demás casos.</summary>
        CifrasUnidas,

        /// <summary>Cualquier costura partía una palabra.</summary>
        TodoUnido,
    }

    /// <summary>Una lectura del texto con costuras: <c>Origen</c> dice de qué posición sale cada carácter.</summary>
    private sealed record TextoLeido(string Texto, IReadOnlyList<int> Origen);

    /// <summary>Un tramo del texto con costuras que hay que ocultar; sin tipo, va sin marcador restaurable.</summary>
    private sealed record Hallazgo(int Inicio, int Fin, string Valor, TipoIdentificadorEnmascarado? Tipo)
    {
        public int Peso => Tipo is null ? 0 : Valor.Length;
    }

    /// <summary>
    /// Una dirección de correo no tiene un final reconocible: al unir «ana@example.test|No autorizamos», la palabra siguiente
    /// parece parte de ella. Si otra lectura da una dirección completa que acaba justo en la costura, y lo que sigue es una
    /// palabra, la dirección acaba ahí. Igual con la palabra de delante, si las separaba un bloque.
    /// </summary>
    private static IEnumerable<Hallazgo> SinPalabrasPegadas(string texto, IReadOnlyList<Hallazgo> hallazgos)
    {
        var correos = hallazgos.Where(h => h.Tipo == TipoIdentificadorEnmascarado.Correo).ToList();
        var finales = correos.Select(h => h.Fin).ToHashSet();
        var principios = correos.Select(h => h.Inicio).ToHashSet();
        return hallazgos.Select(h => h.Tipo == TipoIdentificadorEnmascarado.Correo ? Ajustado(h) : h);

        Hallazgo Ajustado(Hallazgo h)
        {
            var arroba = texto.IndexOf('@', h.Inicio, h.Fin - h.Inicio);
            for (var i = h.Inicio + 1; i < arroba; i++)
                if (principios.Contains(i) && EmpiezaTrasUnaPalabra(h.Inicio, i))
                    h = h with { Inicio = i, Valor = h.Valor[SinCosturas(h.Inicio, i).Length..] };
            for (var i = arroba + 1; i < h.Fin; i++)
                if (finales.Contains(i) && AcabaAntesDeUnaPalabra(i, h.Fin))
                    return h with { Fin = i, Valor = h.Valor[..^SinCosturas(i, h.Fin).Length] };
            return h;
        }

        bool EmpiezaTrasUnaPalabra(int inicio, int hasta) =>
            HayBloque(inicio, hasta) && SinCosturas(inicio, hasta).All(char.IsLetter);

        bool AcabaAntesDeUnaPalabra(int desde, int hasta)
        {
            var palabra = desde;
            while (palabra < hasta && TextoPlanoDeCorreoEntrante.EsCostura(texto[palabra]))
                palabra++;
            var fin = palabra;
            while (fin < hasta && !TextoPlanoDeCorreoEntrante.EsCostura(texto[fin]))
                fin++;
            var siguiente = texto[palabra..fin];
            if (palabra == desde || siguiente.Length == 0 || !siguiente.All(char.IsLetter))
                return false;
            // «ana@correo.com|pras|.es»: lo que sigue continúa el dominio.
            if (SinCosturas(fin, hasta).StartsWith('.'))
                return false;
            if (HayBloque(desde, palabra) || (char.IsUpper(siguiente[0]) && char.IsLower(texto[desde - 1])))
                return true;

            // «ana@example.co|m» es una dirección partida; «ana@example.com|no», una dirección y una palabra.
            var dominio = SinCosturas(texto.LastIndexOf('.', desde - 1) + 1, desde);
            return DominiosHabituales.Contains(dominio) && !DominiosHabituales.Contains(dominio + siguiente);
        }

        bool HayBloque(int desde, int hasta) => texto.AsSpan(desde, hasta - desde).Contains(TextoPlanoDeCorreoEntrante.CosturaDeBloque);

        string SinCosturas(int desde, int hasta) =>
            string.Concat(texto[desde..hasta].Where(c => !TextoPlanoDeCorreoEntrante.EsCostura(c)));
    }

    private static readonly HashSet<string> DominiosHabituales = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "org", "net", "es", "eu", "cat", "eus", "gal", "info", "biz", "edu", "gob", "app", "dev", "pt", "fr", "de", "it", "uk",
    };

    // Cada costura puede delimitar un identificador o unir dos de sus caracteres. Para los formatos
    // compactos de ocho o nueve caracteres (DNI, NIE, CIF, pasaporte, TIE y teléfono nacional) se
    // prueban los dos tamaños desde cada comienzo posible con las mismas reglas que en texto plano.
    private static IEnumerable<Hallazgo> IdentificadoresEntreCosturas(string texto)
    {
        var caracteres = new char[9];
        for (var inicio = 0; inicio < texto.Length; inicio++)
        {
            if (!char.IsLetterOrDigit(texto[inicio]) || (inicio > 0 && char.IsLetterOrDigit(texto[inicio - 1])))
                continue;

            var longitud = 0;
            for (var i = inicio; i < texto.Length && longitud < caracteres.Length; i++)
            {
                if (TextoPlanoDeCorreoEntrante.EsCostura(texto[i]))
                    continue;
                if (!char.IsLetterOrDigit(texto[i]))
                    break;

                caracteres[longitud++] = texto[i];
                if (longitud < 8 || i - inicio + 1 == longitud || (i + 1 < texto.Length && char.IsLetterOrDigit(texto[i + 1])))
                    continue;

                var valor = new string(caracteres, 0, longitud);
                foreach (var tramo in BuscarTramos(valor))
                    if (tramo.Longitud == longitud)
                        yield return new Hallazgo(inicio, i + 1, valor, tramo.Tipo);
            }
        }
    }

    private static TextoLeido Leer(string texto, Lectura lectura)
    {
        var leido = new System.Text.StringBuilder(texto.Length);
        var origen = new List<int>(texto.Length);
        for (var i = 0; i < texto.Length; i++)
        {
            var desde = i;
            if (TextoPlanoDeCorreoEntrante.EsCostura(texto[i]))
            {
                while (i + 1 < texto.Length && TextoPlanoDeCorreoEntrante.EsCostura(texto[i + 1]))
                    i++;
                var une = lectura switch
                {
                    Lectura.Unida => Solo(TextoPlanoDeCorreoEntrante.CosturaDeEtiqueta),
                    Lectura.Separada => Solo(TextoPlanoDeCorreoEntrante.CosturaDeEtiquetaEscapada),
                    Lectura.TodoUnido => true,
                    _ => desde > 0 && char.IsDigit(texto[desde - 1]) && i + 1 < texto.Length && char.IsDigit(texto[i + 1]),
                };
                if (une)
                    continue;
            }

            leido.Append(TextoPlanoDeCorreoEntrante.EsCostura(texto[i]) ? ' ' : texto[i]);
            origen.Add(desde);

            bool Solo(char costura) => texto.AsSpan(desde, i - desde + 1).IndexOfAnyExcept(costura) < 0;
        }

        return new TextoLeido(leido.ToString(), origen);
    }

    private static IEnumerable<Hallazgo> Hallazgos(
        TextoLeido leido, Func<string, IEnumerable<(int Inicio, int Longitud)>> otrosTramos)
    {
        Hallazgo De(int inicio, int longitud, TipoIdentificadorEnmascarado? tipo) => new(
            leido.Origen[inicio], leido.Origen[inicio + longitud - 1] + 1, leido.Texto.Substring(inicio, longitud), tipo);

        var tramos = BuscarTramos(leido.Texto);
        var resto = leido.Texto.ToCharArray();
        foreach (var tramo in tramos)
            Array.Fill(resto, ']', tramo.Inicio, tramo.Longitud);

        return tramos.Select(t => De(t.Inicio, t.Longitud, t.Tipo))
            .Concat(otrosTramos(new string(resto)).Select(t => De(t.Inicio, t.Longitud, null)));
    }

    // Mismo motivo que en TablaMarcadores.Aplicar, sobre la lectura que sale: «[DOC|_1]» sería un marcador.
    private static string DesactivarMarcadores(string texto)
    {
        var salida = Leer(texto, Lectura.Unida);
        var caracteres = texto.ToCharArray();
        foreach (Match m in RegexMarcadorLiteral().Matches(salida.Texto))
        {
            caracteres[salida.Origen[m.Index]] = '(';
            caracteres[salida.Origen[m.Index + m.Length - 1]] = ')';
        }

        return new string(caracteres);
    }

    private sealed class TablaMarcadores
    {
        private readonly Dictionary<(TipoIdentificadorEnmascarado, string), string> _porValor = [];
        private readonly Dictionary<string, int> _contadores = [];
        private readonly List<IdentificadorEnmascarado> _identificadores = [];

        public TablaMarcadores(IReadOnlyList<IdentificadorEnmascarado> previos)
        {
            foreach (var i in previos)
            {
                _porValor[(i.Tipo, i.ValorNormalizado)] = i.Marcador;
                var prefijo = Prefijo(i.Tipo);
                _contadores[prefijo] = Math.Max(_contadores.GetValueOrDefault(prefijo), NumeroDe(i.Marcador));
            }
        }

        /// <summary>Lo que esta tabla ha retirado de los textos que se le han aplicado.</summary>
        public IReadOnlyList<IdentificadorEnmascarado> Identificadores => _identificadores;

        public string Aplicar(string? texto)
        {
            if (string.IsNullOrEmpty(texto))
                return texto ?? string.Empty;

            // Un tramo que ya tenga forma de marcador se desactiva antes de nada. Si no,
            // quien escriba «[DOC_1]» en la orden haría que Restaurar le pusiera el DNI
            // de otra persona en ese sitio.
            texto = RegexMarcadorLiteral().Replace(texto, m => "(" + m.Value[1..^1] + ")");
            return AplicarConMarcadoresValidados(texto);
        }

        public string AplicarConMarcadoresValidados(string texto)
        {
            var tramos = BuscarTramos(texto);
            if (tramos.Count == 0)
                return texto;

            var resultado = new System.Text.StringBuilder(texto.Length);
            var cursor = 0;

            foreach (var tramo in tramos)
            {
                resultado.Append(texto, cursor, tramo.Inicio - cursor);
                resultado.Append(MarcadorDe(texto.Substring(tramo.Inicio, tramo.Longitud), tramo.Tipo));
                cursor = tramo.Inicio + tramo.Longitud;
            }

            resultado.Append(texto, cursor, texto.Length - cursor);
            return resultado.ToString();
        }

        /// <summary>
        /// El mismo documento escrito dos veces es la misma persona: el mismo marcador. Si recibiera dos,
        /// el modelo podría tratarlas como dos.
        /// </summary>
        public string MarcadorDe(string original, TipoIdentificadorEnmascarado tipo)
        {
            var normalizado = Normalizar(original, tipo);
            if (_porValor.TryGetValue((tipo, normalizado), out var marcador))
                return marcador;

            var prefijo = Prefijo(tipo);
            _contadores[prefijo] = _contadores.GetValueOrDefault(prefijo) + 1;
            marcador = $"[{prefijo}_{_contadores[prefijo]}]";
            _porValor[(tipo, normalizado)] = marcador;
            _identificadores.Add(new IdentificadorEnmascarado(marcador, original, normalizado, tipo));
            return marcador;
        }

        private static int NumeroDe(string marcador) =>
            int.TryParse(marcador[(marcador.IndexOf('_') + 1)..^1], out var n) ? n : 0;
    }

    private readonly record struct Tramo(int Inicio, int Longitud, TipoIdentificadorEnmascarado Tipo);

    private static List<Tramo> BuscarTramos(string texto)
    {
        // El orden importa solo para desempatar dos tramos que empiezan en el mismo
        // sitio: gana el primero de esta lista. El correo va delante porque su parte
        // local puede contener algo con forma de DNI. El teléfono va el último: con el
        // mismo tramo («pasaporte 612345678») gana el documento, que es lo que casa a un
        // candidato con el correo.
        var candidatos = new List<Tramo>();
        Añadir(candidatos, RegexCorreo(), texto, TipoIdentificadorEnmascarado.Correo);
        Añadir(candidatos, RegexNie(), texto, TipoIdentificadorEnmascarado.DocumentoPersona);
        Añadir(candidatos, RegexDni(), texto, TipoIdentificadorEnmascarado.DocumentoPersona);
        Añadir(candidatos, RegexDniSinLetraTrasPalabraClave(), texto, TipoIdentificadorEnmascarado.DocumentoPersona);
        Añadir(candidatos, RegexCif(), texto, TipoIdentificadorEnmascarado.NifEmpresa);
        Añadir(candidatos, RegexPasaporteOTie(), texto, TipoIdentificadorEnmascarado.Pasaporte);
        Añadir(candidatos, RegexPasaporteTrasPalabraClave(), texto, TipoIdentificadorEnmascarado.Pasaporte);
        Añadir(candidatos, RegexTelefono(), texto, TipoIdentificadorEnmascarado.Telefono);

        var elegidos = new List<Tramo>();
        var fin = 0;
        foreach (var tramo in candidatos
                     .Select((t, orden) => (t, orden))
                     .OrderBy(x => x.t.Inicio)
                     .ThenByDescending(x => x.t.Longitud)
                     .ThenBy(x => x.orden)
                     .Select(x => x.t))
        {
            if (tramo.Inicio < fin)
                continue;
            elegidos.Add(tramo);
            fin = tramo.Inicio + tramo.Longitud;
        }

        return elegidos;
    }

    private static void Añadir(List<Tramo> destino, Regex regex, string texto, TipoIdentificadorEnmascarado tipo)
    {
        foreach (Match m in regex.Matches(texto))
        {
            // Las expresiones con palabra clave capturan solo el valor en el grupo
            // «valor»: la palabra «DNI» o «pasaporte» se queda en el texto, porque le
            // dice al modelo qué es el marcador.
            var g = m.Groups["valor"];
            var grupo = g.Success ? g : m.Groups[0];
            destino.Add(new Tramo(grupo.Index, grupo.Length, tipo));
        }
    }

    private static string Normalizar(string valor, TipoIdentificadorEnmascarado tipo)
    {
        if (tipo == TipoIdentificadorEnmascarado.Correo)
            return valor.Trim().ToLowerInvariant();

        var compacto = RegexSeparadores().Replace(valor, string.Empty).ToUpperInvariant();
        if (tipo == TipoIdentificadorEnmascarado.DocumentoPersona && char.IsDigit(compacto[0]))
        {
            var digitos = compacto.TakeWhile(char.IsDigit).Count();
            if (digitos == 7)
                compacto = "0" + compacto;
        }

        return compacto;
    }

    private static string Prefijo(TipoIdentificadorEnmascarado tipo) => tipo switch
    {
        TipoIdentificadorEnmascarado.NifEmpresa => "CIF",
        TipoIdentificadorEnmascarado.Correo => "CORREO",
        TipoIdentificadorEnmascarado.Telefono => "TEL",
        _ => "DOC",
    };

    [GeneratedRegex(@"\[(?:DOC|CIF|CORREO|TEL)_\d+\]", RegexOptions.IgnoreCase)]
    private static partial Regex RegexMarcadorLiteral();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}")]
    private static partial Regex RegexCorreo();

    // Internacional: «+» o «00» y un prefijo de país que no empieza por cero (así
    // «000123456» o los ceros de «1.000.000.000» no casan). Nacional: nueve dígitos
    // que empiezan por 6, 7, 8 o 9, seguidos o en las agrupaciones con que se escribe
    // un teléfono (3-3-3, 3-2-2-2, 2-3-2-2) con el mismo separador en todo el número;
    // un separador libre entre cada dígito convertiría «9.10.2026 10:00» en teléfono.
    // Nacional con el prefijo provincial entre paréntesis, «(91) 234 56 78» o
    // «(912) 345 678»: el paréntesis de apertura forma parte del tramo, y esta rama exige
    // que el prefijo empiece por 6-9 y que cierre el paréntesis seguido de las cifras que
    // faltan hasta nueve, así que «(10) 123 45 67» o «(9.10.2026)» no casan. Esta rama
    // admite una letra pegada delante («tel(91) 234 56 78»); la otra no.
    [GeneratedRegex(@"(?:(?<![\p{L}\p{N}@])(?:(?:\+|00)[1-9](?:[ .\-()]{0,3}\d){6,14}|34[6-9]\d{8}|[6-9]\d{8}|[6-9]\d{2}(?<s1>[ .\-])\d{3}\k<s1>\d{3}|[6-9]\d{2}(?<s2>[ .\-])\d{2}\k<s2>\d{2}\k<s2>\d{2}|[6-9]\d(?<s3>[ .\-])\d{3}\k<s3>\d{2}\k<s3>\d{2})|(?<![\p{N}@])(?:\([6-9]\d\)[ .\-]?(?:\d{7}|\d{3}(?<p1>[ .\-])\d{2}\k<p1>\d{2})|\([6-9]\d{2}\)[ .\-]?(?:\d{6}|\d{3}(?<p2>[ .\-])\d{3}|\d{2}(?<p3>[ .\-])\d{2}\k<p3>\d{2})))(?![\p{L}\p{N}@])")]
    private static partial Regex RegexTelefono();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])[XYZ][\s\-]?\d{7}[\s\-]?[A-Z](?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexNie();

    // Siete u ocho dígitos y una letra. El de siete existe: el cero de delante se
    // omite a menudo al escribirlo. También con puntos de miles: «12.345.678-Z».
    [GeneratedRegex(@"(?<![\p{L}\p{N}.])(?:\d{7,8}|\d{1,2}\.\d{3}\.\d{3})[\s\-]?[A-Z](?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexDni();

    // Sin letra solo cuando lo precede la palabra que dice qué es: siete u ocho
    // dígitos sueltos pueden ser cualquier otra cosa.
    [GeneratedRegex(@"\b(?:DNI|NIF|NIE|documento)\b\s*(?:n[º°o.]*\s*)?:?\s*(?<valor>\d{7,8}|\d{1,2}\.\d{3}\.\d{3})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexDniSinLetraTrasPalabraClave();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])[ABCDEFGHJNPQRSUVW][\s\-]?\d{7}[\s\-]?[0-9A-J](?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexCif();

    // Formato del pasaporte español y del número de soporte de la TIE.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])[A-Z]{3}\d{6}(?![\p{L}\p{N}])")]
    private static partial Regex RegexPasaporteOTie();

    // Un pasaporte extranjero no tiene formato fijo: se reconoce por la palabra que
    // lo precede, y el valor tiene que llevar algún dígito («pasaporte francés» no
    // es un número). La búsqueda del dígito va acotada a los doce caracteres del
    // valor: sin tope recorrería hasta el final cualquier ristra de letras.
    [GeneratedRegex(@"\bpasaporte\b\s*(?:n[º°o.]*\s*)?:?\s*(?<valor>(?=[A-Z0-9]{0,11}\d)[A-Z0-9]{5,12})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexPasaporteTrasPalabraClave();

    [GeneratedRegex(@"[\s\-.()]")]
    private static partial Regex RegexSeparadores();
}
