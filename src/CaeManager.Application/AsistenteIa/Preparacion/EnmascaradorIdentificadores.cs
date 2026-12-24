using System.Text.RegularExpressions;
using CaeManager.Domain.Common;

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

    /// <summary>
    /// La parte de un tramo, salvo de un teléfono, que sobresale de otro con el que se solapa. Se retira y se
    /// restaura como los demás, pero no identifica a nadie por sí sola: su valor
    /// normalizado es el texto tal como se escribió.
    /// </summary>
    Fragmento,
}

/// <summary>
/// Un identificador retirado del texto. <see cref="ValorOriginal"/> es el tramo tal
/// como se escribió, para devolverlo al texto; <see cref="ValorNormalizado"/> es el
/// que consumen las validaciones y los Commands (sin espacios, guiones ni puntos, sin
/// el prefijo de país «ES», en mayúsculas, y el DNI de siete dígitos completado con el
/// cero).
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
/// Reconoce el formato de IVA intracomunitario español: «ES» delante de un CIF, un DNI o
/// un NIE, pegado o separado, se retira junto con el identificador, y el mismo
/// identificador con y sin prefijo recibe el mismo marcador: al restaurar, todas sus
/// apariciones llevan la grafía de la primera, como con cualquier otra diferencia de
/// escritura. «es» en minúscula y separado por un espacio es el verbo («el DNI es…») y se
/// queda en el texto.
/// </para>
/// <para>
/// Cuando dos identificadores comparten caracteres, se elige uno y del otro se retiran
/// también las cifras que sobresalen, con su propio marcador.
/// </para>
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

            var tramos = BuscarTramos(texto);
            if (tramos.Count == 0)
                return texto;

            var resultado = new System.Text.StringBuilder(texto.Length);
            var cursor = 0;

            foreach (var tramo in tramos)
            {
                resultado.Append(texto, cursor, tramo.Inicio - cursor);
                var original = texto.Substring(tramo.Inicio, tramo.Longitud);
                var normalizado = Normalizar(original, tramo.Tipo);

                // El mismo documento escrito dos veces es la misma persona: el mismo
                // marcador. Si recibiera dos, el modelo podría tratarlas como dos.
                if (!_porValor.TryGetValue((tramo.Tipo, normalizado), out var marcador))
                {
                    var prefijo = Prefijo(tramo.Tipo);
                    _contadores[prefijo] = _contadores.GetValueOrDefault(prefijo) + 1;
                    marcador = $"[{prefijo}_{_contadores[prefijo]}]";
                    _porValor[(tramo.Tipo, normalizado)] = marcador;
                    _identificadores.Add(new IdentificadorEnmascarado(marcador, original, normalizado, tramo.Tipo));
                }

                resultado.Append(marcador);
                cursor = tramo.Inicio + tramo.Longitud;
            }

            resultado.Append(texto, cursor, texto.Length - cursor);
            return resultado.ToString();
        }

        private static int NumeroDe(string marcador) =>
            int.TryParse(marcador[(marcador.IndexOf('_') + 1)..^1], out var n) ? n : 0;
    }

    private readonly record struct Tramo(int Inicio, int Longitud, TipoIdentificadorEnmascarado Tipo)
    {
        public int Fin => Inicio + Longitud;

        public bool Contiene(Tramo otro) => Inicio <= otro.Inicio && otro.Fin <= Fin;
    }

    /// <summary>
    /// Los tramos que se retiran, ordenados y sin solaparse. Se eligen en tres fases, y
    /// ninguna deshace lo que decidió la anterior:
    /// <list type="number">
    /// <item>Las formas básicas, de izquierda a derecha.</item>
    /// <item>Las formas ampliadas (prefijo de país y otras grafías), en el sitio que quede
    /// libre o en el de un elegido que sea el mismo identificador escrito con menos.</item>
    /// <item>En los huecos, lo que sobresalga de los tramos que no se han elegido.</item>
    /// </list>
    /// </summary>
    private static List<Tramo> BuscarTramos(string texto)
    {
        // El orden importa solo para desempatar dos tramos que empiezan en el mismo
        // sitio: gana el primero de esta lista. El correo va delante porque su parte
        // local puede contener algo con forma de DNI. El teléfono va el último: con el
        // mismo tramo («pasaporte 612345678») gana el documento, que es lo que casa a un
        // candidato con el correo.
        var basicos = new List<Tramo>();
        Añadir(basicos, RegexCorreo(), texto, TipoIdentificadorEnmascarado.Correo);
        Añadir(basicos, RegexNie(), texto, TipoIdentificadorEnmascarado.DocumentoPersona);
        Añadir(basicos, RegexDni(), texto, TipoIdentificadorEnmascarado.DocumentoPersona);
        Añadir(basicos, RegexDniSinLetraTrasPalabraClave(), texto, TipoIdentificadorEnmascarado.DocumentoPersona);
        Añadir(basicos, RegexCif(), texto, TipoIdentificadorEnmascarado.NifEmpresa);
        Añadir(basicos, RegexPasaporteOTie(), texto, TipoIdentificadorEnmascarado.Pasaporte);
        Añadir(basicos, RegexPasaporteTrasPalabraClave(), texto, TipoIdentificadorEnmascarado.Pasaporte);
        Añadir(basicos, RegexTelefono(), texto, TipoIdentificadorEnmascarado.Telefono);

        // La letra final de un documento puede ser la primera del siguiente: la búsqueda
        // sigue en ella y no detrás.
        var ampliados = new List<Tramo>();
        Añadir(ampliados, RegexNieAmpliado(), texto, TipoIdentificadorEnmascarado.DocumentoPersona, m => m.Index + m.Length - 1);
        Añadir(ampliados, RegexDniAmpliado(), texto, TipoIdentificadorEnmascarado.DocumentoPersona, m => m.Index + m.Length - 1);
        Añadir(ampliados, RegexDniAgrupadoAntesDeOtro(), texto, TipoIdentificadorEnmascarado.DocumentoPersona, m => m.Index + m.Length - 1);
        Añadir(ampliados, RegexDocumentoConLetraTrasRaya(), texto, TipoIdentificadorEnmascarado.DocumentoPersona, m => m.Index + m.Length - 1);
        Añadir(ampliados, RegexDniSinLetraTrasPalabraClaveAmpliado(), texto, TipoIdentificadorEnmascarado.DocumentoPersona, m => m.Index + m.Length - 1);
        Añadir(ampliados, RegexCifAmpliado(), texto, TipoIdentificadorEnmascarado.NifEmpresa, m => m.Index + m.Length - 1);

        if (basicos.Count == 0 && ampliados.Count == 0)
            return [];

        var seleccion = new Seleccion(texto);
        var descartados = new List<Tramo>();

        var fin = 0;
        foreach (var tramo in Ordenar(basicos))
        {
            if (tramo.Inicio < fin)
            {
                descartados.Add(tramo);
                continue;
            }

            seleccion.Poner(tramo);
            fin = tramo.Fin;
        }

        foreach (var tramo in Ordenar(ampliados))
            if (!seleccion.Incorporar(tramo))
                descartados.Add(tramo);

        // Las cifras de un teléfono pueden empezar en las de otro número.
        Añadir(descartados, RegexTelefono(), texto, TipoIdentificadorEnmascarado.Telefono, m => m.Index + 1);
        seleccion.CompletarHuecos(descartados);

        return seleccion.Ordenada();
    }

    private static IEnumerable<Tramo> Ordenar(List<Tramo> tramos) => tramos
        .Select((t, orden) => (t, orden))
        .OrderBy(x => x.t.Inicio)
        .ThenByDescending(x => x.t.Longitud)
        .ThenBy(x => x.orden)
        .Select(x => x.t);

    /// <summary>
    /// Los tramos elegidos de un texto. Cada posición sabe qué tramo la ocupa, así que añadir
    /// uno cuesta lo que mide, sin recorrer los demás.
    /// </summary>
    private sealed class Seleccion(string texto)
    {
        private readonly List<Tramo?> _tramos = [];

        // Número del tramo que ocupa cada posición, contando desde uno; cero, ninguno.
        private readonly int[] _ocupante = new int[texto.Length];

        public void Poner(Tramo tramo)
        {
            _tramos.Add(tramo);
            _ocupante.AsSpan(tramo.Inicio, tramo.Longitud).Fill(_tramos.Count);
        }

        public List<Tramo> Ordenada() => _tramos.OfType<Tramo>().OrderBy(t => t.Inicio).ToList();

        /// <summary>
        /// Añade una forma ampliada si su sitio está libre o si los que lo ocupan son el mismo
        /// identificador escrito con menos. Devuelve si la ha añadido.
        /// </summary>
        public bool Incorporar(Tramo tramo)
        {
            var ocupantes = new List<int>();
            for (var i = tramo.Inicio; i < tramo.Fin; i++)
                if (_ocupante[i] != 0 && (ocupantes.Count == 0 || ocupantes[^1] != _ocupante[i]))
                    ocupantes.Add(_ocupante[i]);

            // «12345678 B-12345674»: la letra es del segundo identificador, no la del DNI. El
            // primero la cede solo si los controles de los dos lo dicen.
            Tramo? cedido = null;
            if (ocupantes.Count > 0 && _tramos[ocupantes[0] - 1] is { } anterior
                && anterior.Inicio < tramo.Inicio && anterior.Fin == tramo.Inicio + 1
                && EsDocumentoOEmpresa(anterior.Tipo) && char.IsLetter(texto[anterior.Fin - 1])
                && !EsPalabraDeUnaLetra(tramo, texto) && !ControlCorrecto(anterior, texto) && ControlCorrecto(tramo, texto))
                cedido = SinLetraFinal(anterior, texto);

            if (ocupantes.Skip(cedido is null ? 0 : 1).Any(o => !EsElMismoMasCompleto(tramo, _tramos[o - 1]!.Value, texto)))
                return false;

            foreach (var ocupante in ocupantes)
                Quitar(ocupante);
            if (cedido is { } sinLetra)
                Poner(sinLetra);
            Poner(tramo);
            return true;
        }

        /// <summary>
        /// Retira lo que sobresale de los tramos descartados: como teléfono si lo es, para que
        /// siga siendo un teléfono, y como fragmento si no.
        /// </summary>
        public void CompletarHuecos(List<Tramo> descartados)
        {
            var sobrante = new TipoIdentificadorEnmascarado?[texto.Length];
            foreach (var tramo in descartados.Where(d => !EsPalabraDeUnaLetra(d, texto)))
            {
                // De un correo o un pasaporte identifican también las letras. De los demás
                // pueden sobrar solo el prefijo de país o una palabra de una letra, como en
                // «ES B12345674@ejemplo.es» o «B-12345674 y otra cosa», y ahí no hay nada
                // que retirar.
                var identificanLasLetras = tramo.Tipo is TipoIdentificadorEnmascarado.Correo or TipoIdentificadorEnmascarado.Pasaporte;
                var esTelefono = tramo.Tipo == TipoIdentificadorEnmascarado.Telefono;
                foreach (var (inicio, fin) in Tiras(tramo.Inicio, tramo.Fin, i => _ocupante[i] == 0))
                {
                    if (!identificanLasLetras && texto.AsSpan(inicio, fin - inicio).IndexOfAnyInRange('0', '9') < 0)
                        continue;
                    for (var i = inicio; i < fin; i++)
                        sobrante[i] = esTelefono ? sobrante[i] ?? tramo.Tipo : TipoIdentificadorEnmascarado.Fragmento;
                }
            }

            foreach (var tipo in new[] { TipoIdentificadorEnmascarado.Telefono, TipoIdentificadorEnmascarado.Fragmento })
                foreach (var (inicio, fin) in Tiras(0, texto.Length, i => sobrante[i] == tipo))
                    Poner(new Tramo(inicio, fin - inicio, tipo));
        }

        private void Quitar(int ocupante)
        {
            var tramo = _tramos[ocupante - 1]!.Value;
            _ocupante.AsSpan(tramo.Inicio, tramo.Longitud).Clear();
            _tramos[ocupante - 1] = null;
        }

        // Las tiras seguidas de posiciones que cumplen la condición, sin separadores en los extremos.
        private IEnumerable<(int Inicio, int Fin)> Tiras(int desde, int hasta, Func<int, bool> cumple)
        {
            for (var i = desde; i < hasta; i++)
            {
                if (!cumple(i) || !char.IsLetterOrDigit(texto[i]))
                    continue;

                var (inicio, fin) = (i, i + 1);
                for (; i < hasta && cumple(i); i++)
                    if (char.IsLetterOrDigit(texto[i]))
                        fin = i + 1;
                yield return (inicio, fin);
            }
        }
    }

    /// <summary>
    /// El tramo contiene al elegido y es el mismo identificador escrito entero: con su prefijo
    /// de país («ES 12345678Z»), o con la letra que confirma el control («DNI 12345678.Z»,
    /// «P-1.234.567-D»). Un elegido de otro tipo con su propio control correcto se respeta.
    /// </summary>
    private static bool EsElMismoMasCompleto(Tramo tramo, Tramo elegido, string texto)
    {
        if (!tramo.Contiene(elegido) || !EsDocumentoOEmpresa(elegido.Tipo))
            return false;
        if (tramo.Tipo == elegido.Tipo)
            return Normalizar(tramo, texto) == Normalizar(elegido, texto) || ControlCorrecto(tramo, texto);

        return ControlCorrecto(tramo, texto) && !ControlCorrecto(elegido, texto);
    }

    private static bool EsDocumentoOEmpresa(TipoIdentificadorEnmascarado tipo) =>
        tipo is TipoIdentificadorEnmascarado.DocumentoPersona or TipoIdentificadorEnmascarado.NifEmpresa;

    private static Tramo SinLetraFinal(Tramo tramo, string texto)
    {
        var fin = tramo.Fin - 1;
        while (!char.IsLetterOrDigit(texto[fin - 1]))
            fin--;
        return tramo with { Longitud = fin - tramo.Inicio };
    }

    // «del 20261010 a 20261020»: la «a» es una palabra, no la letra de un CIF.
    private static bool EsPalabraDeUnaLetra(Tramo tramo, string texto) =>
        texto[tramo.Inicio] is 'a' or 'e' or 'u' or 'y' && char.IsWhiteSpace(texto[tramo.Inicio + 1]);

    private static void Añadir(
        List<Tramo> destino, Regex regex, string texto, TipoIdentificadorEnmascarado tipo, Func<Match, int>? siguienteTras = null)
    {
        var m = regex.Match(texto);
        while (m.Success)
        {
            // Las expresiones con palabra clave capturan solo el valor en el grupo
            // «valor»: la palabra «DNI» o «pasaporte» se queda en el texto, porque le
            // dice al modelo qué es el marcador.
            var valor = m.Groups["valor"];
            var (inicio, longitud) = valor.Success ? (valor.Index, valor.Length) : (m.Index, m.Length);

            // El grupo «control» marca las grafías que también podrían ser otra cosa: solo
            // cuentan si el dígito o la letra de control cuadra.
            var aceptado = !m.Groups["control"].Success || ControlCorrecto(texto.Substring(inicio, longitud), tipo);
            if (aceptado)
                destino.Add(new Tramo(inicio, longitud, tipo));

            m = !aceptado ? regex.Match(texto, m.Index + 1)
                : siguienteTras is null ? m.NextMatch()
                : regex.Match(texto, siguienteTras(m));
        }
    }

    private static bool ControlCorrecto(Tramo tramo, string texto) =>
        ControlCorrecto(texto.Substring(tramo.Inicio, tramo.Longitud), tramo.Tipo);

    private static bool ControlCorrecto(string valor, TipoIdentificadorEnmascarado tipo)
    {
        var normalizado = Normalizar(valor, tipo);
        return tipo == TipoIdentificadorEnmascarado.NifEmpresa
            ? ValidadorIdentificacion.EsIdentificacionFiscalValida(normalizado)
            : ValidadorIdentificacion.LetraControlEsperada(normalizado) == normalizado[^1];
    }

    private static string Normalizar(Tramo tramo, string texto) =>
        Normalizar(texto.Substring(tramo.Inicio, tramo.Longitud), tramo.Tipo);

    private static string Normalizar(string valor, TipoIdentificadorEnmascarado tipo)
    {
        if (tipo == TipoIdentificadorEnmascarado.Fragmento)
            return valor;
        if (tipo == TipoIdentificadorEnmascarado.Correo)
            return valor.Trim().ToLowerInvariant();

        var compacto = Compactar(valor);

        // El prefijo de país no forma parte del identificador: «ESB12345674» y «B12345674»
        // son la misma empresa. Ningún CIF, DNI ni NIE empieza por dos letras, así que un
        // «ES» delante solo puede ser el prefijo.
        if (tipo is TipoIdentificadorEnmascarado.DocumentoPersona or TipoIdentificadorEnmascarado.NifEmpresa
            && compacto.StartsWith(PrefijoPais, StringComparison.Ordinal))
            compacto = compacto[PrefijoPais.Length..];

        return tipo == TipoIdentificadorEnmascarado.DocumentoPersona ? CompletarCero(compacto) : compacto;
    }

    /// <summary>
    /// El documento de una persona con la misma normalización que el
    /// <see cref="IdentificadorEnmascarado.ValorNormalizado"/> de los que se retiran, para
    /// compararlos. No quita el prefijo de país: en un documento guardado, «ES» puede ser
    /// el comienzo de un pasaporte.
    /// </summary>
    public static string NormalizarDocumento(string documento) => CompletarCero(Compactar(documento));

    private static string Compactar(string valor) => RegexSeparadores().Replace(valor, string.Empty).ToUpperInvariant();

    private static string CompletarCero(string compacto) =>
        compacto.TakeWhile(char.IsDigit).Count() == 7 ? "0" + compacto : compacto;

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
    [GeneratedRegex(@"(?:(?<![\p{L}\p{N}@])(?:(?:\+|00)[1-9](?:[ .\-()]{0,3}\d){6,14}|[6-9]\d{8}|[6-9]\d{2}(?<s1>[ .\-])\d{3}\k<s1>\d{3}|[6-9]\d{2}(?<s2>[ .\-])\d{2}\k<s2>\d{2}\k<s2>\d{2}|[6-9]\d(?<s3>[ .\-])\d{3}\k<s3>\d{2}\k<s3>\d{2})|(?<![\p{N}@])(?:\([6-9]\d\)[ .\-]?(?:\d{7}|\d{3}(?<p1>[ .\-])\d{2}\k<p1>\d{2})|\([6-9]\d{2}\)[ .\-]?(?:\d{6}|\d{3}(?<p2>[ .\-])\d{3}|\d{2}(?<p3>[ .\-])\d{2}\k<p3>\d{2})))(?![\p{L}\p{N}@])")]
    private static partial Regex RegexTelefono();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])[XYZ][\s\-]?\d{7}[\s\-]?[A-Z](?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexNie();

    // Siete u ocho dígitos y una letra. El de siete existe: el cero de delante se
    // omite a menudo al escribirlo. También con puntos de miles: «12.345.678-Z».
    [GeneratedRegex(@"(?<![\p{L}\p{N}.])(?:\d{7,8}|\d{1,2}\.\d{3}\.\d{3})[\s\-]?[A-Z](?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexDni();

    // Sin letra solo cuando lo precede la palabra que dice qué es: siete u ocho
    // dígitos sueltos pueden ser cualquier otra cosa.
    // Entre la palabra y el valor no hay dos tramos de espacios seguidos: el recorrido es lineal.
    [GeneratedRegex(@"\b(?:DNI|NIF|NIE|documento)\b\s*(?:n[º°o.]*\s*)?(?::\s*)?(?<valor>\d{7,8}|\d{1,2}\.\d{3}\.\d{3})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexDniSinLetraTrasPalabraClave();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])[ABCDEFGHJNPQRSUVW][\s\-]?\d{7}[\s\-]?[0-9A-J](?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexCif();

    private const string PrefijoPais = "ES";

    // Piezas de las formas ampliadas de CIF, DNI y NIE. Todas tienen longitud máxima y
    // ninguna repite sin tope, así que cada posición del texto se examina en un número
    // acotado de pasos. El grupo vacío «control» marca las grafías que solo cuentan con el
    // dígito o la letra de control correctos (ver Añadir).

    // El guion y las rayas con que un procesador de texto lo sustituye.
    private const string Guion = @"\-\u2010-\u2015\u2212";

    // Espacio de la misma línea, también el duro y el fino.
    private const string Espacio = @"\p{Zs}\t";

    private const string ConControl = "(?<control>)";

    // Donde puede empezar un identificador: tras algo que no sea letra ni número, o pegado
    // al rótulo que dice qué es («NIF12345678Z»), que se queda en el texto.
    private const string Inicio = @"(?:(?<![\p{L}\p{N}])|(?<=(?<![\p{L}\p{N}])(?:CIF|DNI|NIE|NIF)))";

    private const string Final = @"(?![\p{L}\p{N}])";

    // Prefijo de país, opcional: pegado o con guion en cualquier grafía; con espacio o punto,
    // solo en mayúsculas, porque «es» suelto en minúscula es el verbo. También lo es en
    // mayúsculas detrás del rótulo: «EL DNI ES 12345678Z». Tras un punto o una arroba pegados
    // a otra palabra solo cuenta pegado: «EMPRESA.ES B12345674» es un dominio.
    private const string Pais =
        @"(?:ES|(?<![\p{L}\p{N}][.@])(?:ES[" + Guion + @"]|(?-i:ES)\.|(?<!(?<![\p{L}\p{N}])(?:CIF|DNI|NIE|NIF|documento)\s{0,3})(?-i:ES)["
        + Espacio + "]))?";

    // Los dos grupos de tres cifras que siguen a la primera agrupación, que es la que
    // empieza el número. Con espacios o guiones puede ser también un importe, una referencia
    // o una lista de números, y decide el control.
    private const string MilesConPunto = @"(?<!\p{N}\.\d{1,2})\.\d{3}\.\d{3}";
    private const string MilesConGuion = @"(?<!\p{N}[" + Guion + @"]\d{1,2})[" + Guion + @"]\d{3}[" + Guion + @"]\d{3}";
    private const string MilesConEspacio = "[" + Espacio + @"]\d{3}[" + Espacio + @"]\d{3}";
    private const string Miles = "(?:" + MilesConPunto + "|(?:" + MilesConGuion + "|" + MilesConEspacio + ")" + ConControl + ")";

    private const string LetraFinal = @"[\s." + Guion + "]?[A-Z]" + Final;
    private const string LetraFinalSinEspacio = "[." + Guion + "]?[A-Z]" + Final;

    // «DNI 12345678 - Z»: solo tras el rótulo, en mayúscula, con el control correcto y sin que
    // la letra empiece otra palabra u otro identificador («DNI 12345678 - J.PEREZ»).
    private const string LetraFinalTrasRaya =
        @"(?:\s[" + Guion + @"]\s?|[" + Guion + @"]\s)" + ConControl + @"(?-i:[A-Z])(?![.'\u2019@_/" + Guion + @"]?[\p{L}\p{N}])";

    private const string LetraEmpresa = "[ABCDEFGHJNPQRSUVW]";
    private const string ControlEmpresa = @"(?:[\s" + Guion + @"]?[0-9]|[\s." + Guion + "]?[A-J])";

    // Con el control numérico, la agrupación habitual lo incluye: «B-12.345.674».
    private const string CifrasAgrupadasEmpresa = @"(?:\d{2}" + Miles + @"|\d" + Miles + ControlEmpresa + ")";

    [GeneratedRegex(
        Inicio + Pais + "[XYZ](?:"
        + @"[\s." + Guion + @"]?\d{7}" + LetraFinal
        + "|[." + Guion + @"]?\d" + MilesConPunto + LetraFinal
        + "|[." + Guion + @"]?\d" + MilesConGuion + ConControl + LetraFinalSinEspacio
        + "|[" + Espacio + "]" + ConControl + @"\d(?:" + MilesConPunto + "|" + MilesConGuion + ")" + LetraFinal
        + "|[" + Espacio + "." + Guion + @"]?\d" + MilesConEspacio + ConControl + LetraFinal
        + ")", RegexOptions.IgnoreCase)]
    private static partial Regex RegexNieAmpliado();

    // Tras una cifra y un punto («1.12345678Z», el primero de una lista) la letra va pegada
    // o con guion, para distinguirlo de un decimal seguido de una palabra.
    [GeneratedRegex(
        Inicio + Pais + "(?:"
        + @"(?:(?<!\p{N}\.)\d{7,8}|\d{1,2}" + MilesConPunto + ")" + LetraFinal
        + @"|(?<=\p{N}\.)\d{7,8}[" + Guion + "]?[A-Z]" + Final
        + @"|(?<=\p{N}\.)" + ConControl + @"\d{1,2}\.\d{3}\.\d{3}[" + Guion + "]?[A-Z]" + Final
        + @"|\d{1,2}" + MilesConGuion + ConControl + LetraFinalSinEspacio
        + @"|\d{1,2}" + MilesConEspacio + ConControl + LetraFinal
        + ")", RegexOptions.IgnoreCase)]
    private static partial Regex RegexDniAmpliado();

    // Las cifras agrupadas con espacios y seguidas de otro identificador son un documento sin
    // letra: «12 345 678 B-12345674». Si la letra es la suya, gana el tramo que la lleva.
    [GeneratedRegex(Inicio + Pais + @"\d{1,2}" + MilesConEspacio + @"(?=\s[A-Z][\s" + Guion + @"]?\d{7})", RegexOptions.IgnoreCase)]
    private static partial Regex RegexDniAgrupadoAntesDeOtro();

    [GeneratedRegex(
        @"\b(?:DNI|NIF|NIE|documento)(?!\p{L})\s*(?:n[º°o.]*\s*)?(?::\s*)?(?<valor>" + Pais
        + @"(?:(?:[XYZ][\s" + Guion + @"]?)?\d{7}|\d{8}|\d{1,2}" + MilesConPunto + ")" + LetraFinalTrasRaya + ")",
        RegexOptions.IgnoreCase)]
    private static partial Regex RegexDocumentoConLetraTrasRaya();

    [GeneratedRegex(
        @"\b(?:(?:DNI|NIF|NIE)(?!\p{L})\s*(?:n[º°o.]*\s*)?(?::\s*)?(?<valor>" + Pais + @"(?:\d{7,8}|\d{1,2}(?:" + MilesConPunto + "|" + MilesConGuion + "|" + MilesConEspacio + ")))"
        + @"|documento\b\s*(?:n[º°o.]*\s*)?(?::\s*)?(?<valor>" + Pais + @"(?:\d{7,8}|\d{1,2}(?:" + MilesConPunto + "|" + MilesConGuion + "))))" + Final,
        RegexOptions.IgnoreCase)]
    private static partial Regex RegexDniSinLetraTrasPalabraClaveAmpliado();

    // Con un punto o un espacio tras la letra y las cifras agrupadas, la letra va en
    // mayúscula y se exige el control: «asciende a 12.345.678 euros» es un importe.
    [GeneratedRegex(
        Inicio + Pais + "(?:"
        + LetraEmpresa + @"[\s" + Guion + @"]?\d{7}" + ControlEmpresa
        + "|(?-i:" + LetraEmpresa + @")\." + ConControl + @"\d{7}" + ControlEmpresa
        + "|" + LetraEmpresa + "[" + Guion + "]?" + CifrasAgrupadasEmpresa
        + "|(?-i:" + LetraEmpresa + ")[." + Espacio + "]" + ConControl + CifrasAgrupadasEmpresa
        + ")" + Final, RegexOptions.IgnoreCase)]
    private static partial Regex RegexCifAmpliado();

    // Formato del pasaporte español y del número de soporte de la TIE.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])[A-Z]{3}\d{6}(?![\p{L}\p{N}])")]
    private static partial Regex RegexPasaporteOTie();

    // Un pasaporte extranjero no tiene formato fijo: se reconoce por la palabra que
    // lo precede, y el valor tiene que llevar algún dígito («pasaporte francés» no
    // es un número). La búsqueda del dígito va acotada a los doce caracteres del
    // valor: sin tope recorrería hasta el final cualquier ristra de letras.
    [GeneratedRegex(@"\bpasaporte\b\s*(?:n[º°o.]*\s*)?(?::\s*)?(?<valor>(?=[A-Z0-9]{0,11}\d)[A-Z0-9]{5,12})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexPasaporteTrasPalabraClave();

    [GeneratedRegex(@"[\s.()" + Guion + "]")]
    private static partial Regex RegexSeparadores();
}
