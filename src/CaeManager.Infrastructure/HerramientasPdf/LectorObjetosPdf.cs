using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Lee por su texto todos los objetos de un PDF, uno detrás de otro, sin seguir su tabla de referencias. Cada lector resuelve
/// a su manera las tablas (híbridas, reconstruidas, de revisiones anteriores), así que un objeto que uno no ve puede ser el que
/// abra otro. Aquí da igual: se leen los que estén escritos, en claro o en un flujo de objetos comprimido.
///
/// <para>
/// Es estricto a propósito, porque su «sí» significa «lo he leído todo». Dice que no en cuanto encuentra algo que no
/// entiende, algo que dos lectores podrían entender de dos maneras (un flujo de objetos cuya longitud no cuadra, con otro filtro
/// que una sola pasada de Flate o con parámetros), o el principio de un objeto donde no debería haberlo: dentro de una cadena, un
/// comentario o los datos de un flujo, que es donde una tabla fabricada podría apuntar. Los lectores tampoco coinciden en qué
/// es un blanco: pdfium, el de Chrome y Edge, cuenta como tales los bytes 0x80 y 0xFF, y ahí termina un nombre.
/// </para>
/// </summary>
internal sealed class LectorObjetosPdf
{
    internal sealed record Nombre(string Valor);

    internal sealed record Texto(string Valor);

    internal sealed record Referencia(int Numero);

    /// <summary>Un número, un booleano o nulo: nada de lo que aquí se mira depende de su valor, salvo los enteros.</summary>
    internal sealed record Simple(long? Entero);

    internal sealed record Lista(List<object> Elementos);

    /// <summary>Con las claves repetidas, si las hay: unos lectores se quedan con la primera y otros con la última.</summary>
    internal sealed record Diccionario(List<KeyValuePair<string, object>> Elementos)
    {
        public IEnumerable<object> De(string clave) => Elementos.Where(e => e.Key == clave).Select(e => e.Value);

        public bool Tiene(string clave) => Elementos.Exists(e => e.Key == clave);
    }

    private sealed class NoSeEntiendeException : Exception;

    private const int ProfundidadMaxima = 64;

    /// <summary>Un comentario más largo no es un comentario: cabe en él un archivo entero.</summary>
    private const int LongitudMaximaComentario = 1024;

    private readonly byte[] _datos;
    private readonly Action<object> _alLeer;
    private readonly long _maximoBytes;
    private readonly int _maximoObjetos;
    private int _posicion;
    private int _objetos;
    private long _descomprimidos;
    private bool _cifrado;
    private bool _conFlujosDeObjetos;

    private LectorObjetosPdf(byte[] datos, Action<object> alLeer, int maximoObjetos, long maximoBytes)
    {
        _datos = datos;
        _alLeer = alLeer;
        _maximoObjetos = maximoObjetos;
        _maximoBytes = maximoBytes;
    }

    /// <summary>
    /// Entrega a <paramref name="alLeer"/> el valor de cada objeto, y los diccionarios de cada tabla de referencias.
    /// <c>false</c> si no se ha podido leer todo: lo entregado hasta entonces no dice nada de lo que falta.
    /// </summary>
    public static bool LeerTodos(byte[] pdf, Action<object> alLeer, int maximoObjetos, long maximoBytes)
    {
        try
        {
            new LectorObjetosPdf(pdf, alLeer, maximoObjetos, maximoBytes).LeerArchivo();
            return true;
        }
        catch (Exception ex) when (ex is NoSeEntiendeException or InvalidDataException)
        {
            return false;
        }
    }

    private void LeerArchivo()
    {
        var iniciosDeObjeto = new HashSet<int>();
        var iniciosDeTabla = new HashSet<int>();
        var enteros = new Dictionary<int, List<long>>();
        var longitudesPorComprobar = new List<(int Numero, long Longitud)>();

        while (true)
        {
            SaltarBlancos();
            if (_posicion == _datos.Length)
                break;

            if (char.IsAsciiDigit((char)_datos[_posicion]))
            {
                var numero = LeerEnteroSuelto();
                LeerEnteroSuelto();
                SaltarBlancos();
                iniciosDeObjeto.Add(_posicion);
                Exigir("obj");
                LeerObjeto(numero, enteros, longitudesPorComprobar);
                continue;
            }

            switch (LeerPalabra())
            {
                case "xref":
                    iniciosDeTabla.Add(LeerTablaDeReferencias());
                    break;
                case "startxref":
                    LeerEnteroSuelto();
                    break;
                default:
                    throw new NoSeEntiendeException();
            }
        }

        // La longitud de un flujo puede estar en otro objeto, y ese objeto, repetido en otra revisión.
        if (longitudesPorComprobar.Exists(l =>
                !enteros.TryGetValue(l.Numero, out var valores) || valores.Exists(valor => !Cuadra(valor, l.Longitud))))
            throw new NoSeEntiendeException();

        // En un PDF cifrado, lo que otro lector ve en un flujo de objetos no es lo que hay escrito en él.
        if (_cifrado && _conFlujosDeObjetos)
            throw new NoSeEntiendeException();

        if (HayOtra("obj"u8, iniciosDeObjeto, PuedeSeguirAUnNumero) || HayOtra("trailer"u8, iniciosDeTabla, _ => true))
            throw new NoSeEntiendeException();
    }

    private void LeerObjeto(int numero, Dictionary<int, List<long>> enteros, List<(int, long)> longitudesPorComprobar)
    {
        ContarObjeto();
        var valor = LeerValor(0);
        _alLeer(valor);
        if (valor is Simple { Entero: { } entero })
        {
            if (!enteros.TryGetValue(numero, out var valores))
                enteros[numero] = valores = [];
            valores.Add(entero);
        }

        SaltarBlancos();
        var palabra = LeerPalabra();
        if (palabra == "stream")
        {
            LeerFlujo(valor as Diccionario ?? throw new NoSeEntiendeException(), longitudesPorComprobar);
            SaltarBlancos();
            palabra = LeerPalabra();
        }

        if (palabra != "endobj")
            throw new NoSeEntiendeException();
    }

    private void LeerFlujo(Diccionario diccionario, List<(int, long)> longitudesPorComprobar)
    {
        // Con otro final de línea, unos lectores empiezan a leer en un sitio y otros en otro.
        if (Empieza("\r\n"u8))
            _posicion += 2;
        else if (Empieza("\n"u8))
            _posicion++;
        else
            throw new NoSeEntiendeException();

        var inicio = _posicion;
        var longitud = _datos.AsSpan(inicio).IndexOf("endstream"u8);
        if (longitud < 0)
            throw new NoSeEntiendeException();
        _posicion = inicio + longitud + "endstream".Length;

        // No se exige /Type: hay lectores que no lo miran.
        if (!diccionario.Tiene("/First") && !diccionario.De("/Type").Any(tipo => tipo is Nombre { Valor: "/ObjStm" }))
            return;
        _conFlujosDeObjetos = true;

        switch (Unico(diccionario, "/Length"))
        {
            case Simple { Entero: { } declarada } when Cuadra(declarada, longitud):
                break;
            case Referencia referencia:
                longitudesPorComprobar.Add((referencia.Numero, longitud));
                break;
            default:
                throw new NoSeEntiendeException();
        }

        if (Unico(diccionario, "/N") is not Simple { Entero: { } cuantos } || Unico(diccionario, "/First") is not Simple { Entero: { } primero }
            || diccionario.Tiene("/DecodeParms") || diccionario.Tiene("/DP") || diccionario.Tiene("/F"))
            throw new NoSeEntiendeException();

        var filtro = diccionario.Tiene("/Filter") ? Unico(diccionario, "/Filter") : null;
        if (filtro is Lista { Elementos: [var unico] })
            filtro = unico;
        var contenido = filtro switch
        {
            null => _datos[inicio..(inicio + longitud)],
            Nombre { Valor: "/FlateDecode" } => Descomprimir(inicio, longitud),
            _ => throw new NoSeEntiendeException(),
        };
        _objetos = new LectorObjetosPdf(contenido, _alLeer, _maximoObjetos - _objetos, 0).LeerFlujoDeObjetos(cuantos, primero) + _objetos;
    }

    /// <summary>
    /// Cada objeto se lee desde la posición que declara la cabecera, que es la que usan los demás lectores. Tienen que ir en
    /// orden y sin solaparse: si no, uno podría empezar dentro de una cadena de otro.
    /// </summary>
    private int LeerFlujoDeObjetos(long cuantos, long primero)
    {
        if (cuantos < 0 || cuantos > _maximoObjetos || primero < 0 || primero > _datos.Length)
            throw new NoSeEntiendeException();

        var posiciones = new long[cuantos];
        for (var i = 0; i < cuantos; i++)
        {
            LeerEnteroSuelto();
            posiciones[i] = primero + LeerEnteroSuelto();
        }

        if (_posicion > primero)
            throw new NoSeEntiendeException();

        foreach (var posicion in posiciones)
        {
            if (posicion < _posicion || posicion > _datos.Length)
                throw new NoSeEntiendeException();
            _posicion = (int)posicion;
            ContarObjeto();
            _alLeer(LeerValor(0));
        }

        return _objetos;
    }

    private byte[] Descomprimir(int inicio, int longitud)
    {
        using var origen = new ZLibStream(new MemoryStream(_datos, inicio, longitud, writable: false), CompressionMode.Decompress);
        using var destino = new MemoryStream();
        var bloque = new byte[81_920];
        int leidos;
        while ((leidos = origen.Read(bloque)) > 0)
        {
            _descomprimidos += leidos;
            if (_descomprimidos > _maximoBytes)
                throw new NoSeEntiendeException();
            destino.Write(bloque, 0, leidos);
        }

        return destino.ToArray();
    }

    /// <summary>Devuelve dónde está la palabra <c>trailer</c>.</summary>
    private int LeerTablaDeReferencias()
    {
        while (true)
        {
            SaltarBlancos();
            var inicio = _posicion;
            var palabra = LeerPalabra();
            if (palabra == "trailer")
            {
                _alLeer(LeerValor(0) as Diccionario ?? throw new NoSeEntiendeException());
                return inicio;
            }

            if (palabra is not ("n" or "f") && !palabra.All(char.IsAsciiDigit))
                throw new NoSeEntiendeException();
        }
    }

    private object LeerValor(int profundidad)
    {
        if (profundidad > ProfundidadMaxima)
            throw new NoSeEntiendeException();

        SaltarBlancos();
        if (_posicion >= _datos.Length)
            throw new NoSeEntiendeException();

        switch (_datos[_posicion])
        {
            case (byte)'/':
                return new Nombre(LeerNombre());
            case (byte)'(':
                return new Texto(LeerCadena());
            case (byte)'[':
                _posicion++;
                return new Lista(LeerHasta("]"u8, profundidad));
            case (byte)'<' when Empieza("<<"u8):
                _posicion += 2;
                return ADiccionario(LeerHasta(">>"u8, profundidad));
            case (byte)'<':
                return new Texto(LeerCadenaHexadecimal());
        }

        var palabra = LeerPalabra();
        if (palabra is "true" or "false" or "null")
            return new Simple(null);
        if (!palabra.All(c => char.IsAsciiDigit(c) || c is '+' or '-' or '.') || !palabra.Any(char.IsAsciiDigit))
            throw new NoSeEntiendeException();

        var entero = long.TryParse(palabra, NumberStyles.None, CultureInfo.InvariantCulture, out var leido) ? leido : (long?)null;
        return entero is { } numero && IntentarLeerReferencia(numero) is { } referencia ? referencia : new Simple(entero);
    }

    /// <summary>«N G R» es un solo valor; si no sigue así, no se avanza.</summary>
    private Referencia? IntentarLeerReferencia(long numero)
    {
        var vuelta = _posicion;
        SaltarBlancos();
        if (_posicion < _datos.Length && char.IsAsciiDigit((char)_datos[_posicion]) && LeerPalabra().All(char.IsAsciiDigit))
        {
            SaltarBlancos();
            if (_posicion < _datos.Length && _datos[_posicion] == 'R' && LeerPalabra() == "R")
                return new Referencia(checked((int)Math.Min(numero, int.MaxValue)));
        }

        _posicion = vuelta;
        return null;
    }

    private List<object> LeerHasta(ReadOnlySpan<byte> cierre, int profundidad)
    {
        var elementos = new List<object>();
        while (true)
        {
            SaltarBlancos();
            if (Empieza(cierre))
            {
                _posicion += cierre.Length;
                return elementos;
            }

            elementos.Add(LeerValor(profundidad + 1));
        }
    }

    private Diccionario ADiccionario(List<object> elementos)
    {
        if (elementos.Count % 2 != 0)
            throw new NoSeEntiendeException();

        var pares = new List<KeyValuePair<string, object>>(elementos.Count / 2);
        for (var i = 0; i < elementos.Count; i += 2)
            pares.Add(new((elementos[i] as Nombre ?? throw new NoSeEntiendeException()).Valor, elementos[i + 1]));
        _cifrado |= pares.Exists(par => par.Key == "/Encrypt");
        return new Diccionario(pares);
    }

    /// <summary>
    /// Con la barra, y con los caracteres codificados ya traducidos: <c>/Java#53cript</c> es <c>/JavaScript</c>. No se admite
    /// lo que otro lector podría cortar o traducir de otra manera: un «#» sin sus dos cifras, un blanco que solo lo es para
    /// algunos o un carácter de control.
    /// </summary>
    private string LeerNombre()
    {
        var nombre = new StringBuilder("/");
        for (_posicion++; _posicion < _datos.Length && !EsBlanco(_datos[_posicion]) && !EsDelimitador(_datos[_posicion]); _posicion++)
        {
            if (_datos[_posicion] == '#')
            {
                if (_posicion + 2 >= _datos.Length
                    || !char.IsAsciiHexDigit((char)_datos[_posicion + 1]) || !char.IsAsciiHexDigit((char)_datos[_posicion + 2]))
                    throw new NoSeEntiendeException();
                nombre.Append((char)((Hexadecimal(_datos[_posicion + 1]) << 4) | Hexadecimal(_datos[_posicion + 2])));
                _posicion += 2;
            }
            else if (_datos[_posicion] < ' ' || EsBlancoParaAlguno(_datos[_posicion]))
            {
                throw new NoSeEntiendeException();
            }
            else
            {
                nombre.Append((char)_datos[_posicion]);
            }
        }

        return nombre.ToString();
    }

    private string LeerCadena()
    {
        var texto = new StringBuilder();
        var abiertos = 1;
        for (_posicion++; _posicion < _datos.Length; _posicion++)
        {
            var c = (char)_datos[_posicion];
            switch (c)
            {
                case '(':
                    abiertos++;
                    break;
                case ')' when --abiertos == 0:
                    _posicion++;
                    return texto.ToString();
                case '\\':
                    LeerEscape(texto);
                    continue;
            }

            texto.Append(c);
        }

        throw new NoSeEntiendeException();
    }

    private void LeerEscape(StringBuilder texto)
    {
        if (++_posicion >= _datos.Length)
            throw new NoSeEntiendeException();

        var c = (char)_datos[_posicion];
        if (c is >= '0' and <= '7')
        {
            var valor = c - '0';
            for (var cifras = 1; cifras < 3 && _posicion + 1 < _datos.Length && _datos[_posicion + 1] is >= (byte)'0' and <= (byte)'7'; cifras++)
                valor = valor * 8 + _datos[++_posicion] - '0';
            texto.Append((char)(valor & 0xFF));
            return;
        }

        if (c == '\r' && _posicion + 1 < _datos.Length && _datos[_posicion + 1] == '\n')
            _posicion++;
        if (c is '\r' or '\n')
            return; // Una línea partida: la barra y el salto no son texto.
        texto.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', _ => c });
    }

    private string LeerCadenaHexadecimal()
    {
        var texto = new StringBuilder();
        var pendiente = -1;
        for (_posicion++; _posicion < _datos.Length; _posicion++)
        {
            var c = _datos[_posicion];
            if (c == '>')
            {
                _posicion++;
                if (pendiente >= 0)
                    texto.Append((char)(pendiente << 4));
                return texto.ToString();
            }

            if (EsBlanco(c))
                continue;
            if (!char.IsAsciiHexDigit((char)c))
                throw new NoSeEntiendeException();
            if (pendiente < 0)
            {
                pendiente = Hexadecimal(c);
            }
            else
            {
                texto.Append((char)((pendiente << 4) | Hexadecimal(c)));
                pendiente = -1;
            }
        }

        throw new NoSeEntiendeException();
    }

    private int LeerEnteroSuelto()
    {
        SaltarBlancos();
        return int.TryParse(LeerPalabra(), NumberStyles.None, CultureInfo.InvariantCulture, out var valor)
            ? valor
            : throw new NoSeEntiendeException();
    }

    private void Exigir(string palabra)
    {
        if (LeerPalabra() != palabra)
            throw new NoSeEntiendeException();
    }

    /// <summary>Hasta el siguiente blanco o delimitador. Ninguna palabra de un PDF es larga.</summary>
    private string LeerPalabra()
    {
        var inicio = _posicion;
        while (_posicion < _datos.Length && !EsBlanco(_datos[_posicion]) && !EsDelimitador(_datos[_posicion]))
            _posicion++;
        return _posicion - inicio is > 0 and <= 64
            ? Encoding.Latin1.GetString(_datos, inicio, _posicion - inicio)
            : throw new NoSeEntiendeException();
    }

    private void SaltarBlancos()
    {
        while (_posicion < _datos.Length)
        {
            if (EsBlanco(_datos[_posicion]))
            {
                _posicion++;
                continue;
            }

            if (_datos[_posicion] != '%')
                return;

            var inicio = _posicion;
            while (_posicion < _datos.Length && _datos[_posicion] is not ((byte)'\r' or (byte)'\n'))
                _posicion++;
            if (_posicion - inicio > LongitudMaximaComentario)
                throw new NoSeEntiendeException();
        }
    }

    /// <summary>Si la palabra aparece, donde <paramref name="cuenta"/> diga que importa, en un sitio que no se ha leído como tal.</summary>
    private bool HayOtra(ReadOnlySpan<byte> palabra, HashSet<int> conocidas, Func<int, bool> cuenta)
    {
        for (var desde = 0; ;)
        {
            var relativo = _datos.AsSpan(desde).IndexOf(palabra);
            if (relativo < 0)
                return false;
            var posicion = desde + relativo;
            desde = posicion + palabra.Length;
            if (!conocidas.Contains(posicion) && cuenta(posicion))
                return true;
        }
    }

    /// <summary>
    /// Si lo que hay antes puede ser «N G», con los blancos y los números que admita cualquier lector. Tras un salto de línea
    /// también, porque lo anterior puede ser un comentario. No basta un blanco o una cifra sueltos: en los datos de una imagen
    /// grande salen por azar.
    /// </summary>
    private bool PuedeSeguirAUnNumero(int posicion)
    {
        var i = posicion - 1;
        for (; i >= 0 && EsBlancoParaAlguno(_datos[i]); i--)
            if (_datos[i] is (byte)'\r' or (byte)'\n')
                return true;

        var finDelNumero = i;
        while (i >= 0 && (char.IsAsciiDigit((char)_datos[i]) || _datos[i] is (byte)'.' or (byte)'-' or (byte)'+'))
            i--;
        return i < finDelNumero && i >= 0 && EsBlancoParaAlguno(_datos[i]);
    }

    private void ContarObjeto()
    {
        if (++_objetos > _maximoObjetos)
            throw new NoSeEntiendeException();
    }

    private static object? Unico(Diccionario diccionario, string clave) =>
        diccionario.De(clave).ToList() is [var valor] ? valor : throw new NoSeEntiendeException();

    /// <summary>Entre los datos y <c>endstream</c> cabe un final de línea que la longitud no cuenta.</summary>
    private static bool Cuadra(long declarada, long medida) => medida - declarada is >= 0 and <= 2;

    private bool Empieza(ReadOnlySpan<byte> texto) => _datos.AsSpan(_posicion).StartsWith(texto);

    private static int Hexadecimal(byte cifra) => char.IsAsciiDigit((char)cifra) ? cifra - '0' : (cifra | 0x20) - 'a' + 10;

    private static bool EsBlanco(byte valor) => valor is 0 or 9 or 10 or 12 or 13 or 32;

    /// <summary>Además de los de la norma, los que cuentan como tales pdfium (0x80 y 0xFF) y pdf.js al reconstruir (0x0B y 0xA0).</summary>
    private static bool EsBlancoParaAlguno(byte valor) => EsBlanco(valor) || valor is 0x0B or 0x80 or 0xA0 or 0xFF;

    private static bool EsDelimitador(byte valor) =>
        valor is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';
}
