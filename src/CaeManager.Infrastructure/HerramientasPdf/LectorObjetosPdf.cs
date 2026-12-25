using System.Collections;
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
/// que una sola pasada de Flate o con parámetros). Los lectores tampoco coinciden en qué es un blanco: pdfium, el de Chrome y
/// Edge, cuenta como tales los bytes 0x80 y 0xFF, y ahí termina un nombre.
/// </para>
///
/// <para>
/// Un objeto también se puede esconder dentro de una cadena, un comentario o los datos de un flujo. A un lector solo le llega
/// por dos caminos, y se cierran los dos: que una tabla de referencias apunte ahí (todas tienen que apuntar a objetos y tablas
/// ya leídos), o que reconstruya un archivo con la tabla rota buscando «N G obj» por todo el texto (no puede quedar ninguno sin leer).
/// </para>
///
/// <para>
/// El trabajo es proporcional al tamaño: cada recorrido se cuenta en pasos (<see cref="Contar"/>) y, si pasan de un tope por
/// byte, el archivo cuenta como no leído. Se cuentan pasos y no tiempo para que el resultado no dependa de la máquina.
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

    /// <summary>Leer un archivo corriente cuesta entre dos y cinco pasos por byte.</summary>
    private const int MaximoPasosPorByte = 16;

    /// <summary>Lo que ocupa cada fila de una tabla de referencias (ISO 32000-1, 7.5.4). Hay lectores que las leen por su tamaño.</summary>
    private const int LongitudDeFila = 20;
    private const int CifrasDePosicion = 10;
    private const int CifrasDeGeneracion = 5;

    private readonly byte[] _datos;
    private readonly Action<object> _alLeer;
    private readonly long _maximoBytes;
    private readonly int _maximoObjetos;
    private readonly int _maximoPasosPorByte;
    private int _posicion;
    private int _objetos;
    private long _descomprimidos;
    private long _pasos;
    private byte[]? _bloque;
    private bool _cifrado;
    private bool _conFlujosDeObjetos;

    /// <summary>
    /// Dónde empieza cada objeto y cada tabla de referencias, y adónde apuntan las tablas: un bit por byte del archivo. Las
    /// posiciones y los números los elige quien escribe el archivo, así que no se usan tablas de dispersión.
    /// </summary>
    private readonly BitArray _objetosLeidos;
    private readonly BitArray _tablasLeidas;
    private readonly BitArray _apuntadosComoObjeto;
    private readonly BitArray _apuntadosComoTabla;

    /// <summary>El menor y el mayor valor de cada objeto que es un entero, que puede estar repetido en otra revisión.</summary>
    private readonly SortedDictionary<int, (long Menor, long Mayor)> _enteros = [];

    private LectorObjetosPdf(byte[] datos, Action<object> alLeer, int maximoObjetos, long maximoBytes, int maximoPasosPorByte)
    {
        _datos = datos;
        _alLeer = alLeer;
        _maximoObjetos = maximoObjetos;
        _maximoBytes = maximoBytes;
        _maximoPasosPorByte = maximoPasosPorByte;
        _objetosLeidos = new BitArray(datos.Length);
        _tablasLeidas = new BitArray(datos.Length);
        _apuntadosComoObjeto = new BitArray(datos.Length);
        _apuntadosComoTabla = new BitArray(datos.Length);
    }

    /// <summary>
    /// Entrega a <paramref name="alLeer"/> el valor de cada objeto, y los diccionarios de cada tabla de referencias.
    /// <c>false</c> si no se ha podido leer todo: lo entregado hasta entonces no dice nada de lo que falta.
    /// </summary>
    public static bool LeerTodos(byte[] pdf, Action<object> alLeer, int maximoObjetos, long maximoBytes) =>
        LeerTodos(pdf, alLeer, maximoObjetos, maximoBytes, out _);

    /// <param name="pasos">El trabajo que ha costado, también si no se ha podido leer todo.</param>
    internal static bool LeerTodos(byte[] pdf, Action<object> alLeer, int maximoObjetos, long maximoBytes, out long pasos,
        int maximoPasosPorByte = MaximoPasosPorByte)
    {
        var lector = new LectorObjetosPdf(pdf, alLeer, maximoObjetos, maximoBytes, maximoPasosPorByte);
        try
        {
            lector.LeerArchivo();
            return true;
        }
        catch (Exception ex) when (ex is NoSeEntiendeException or InvalidDataException)
        {
            return false;
        }
        finally
        {
            pasos = lector._pasos;
        }
    }

    private void Contar(long pasos)
    {
        _pasos += pasos;
        if (_pasos > _maximoPasosPorByte * (_datos.Length + _descomprimidos + 1024))
            throw new NoSeEntiendeException();
    }

    private void LeerArchivo()
    {
        // Dónde está la palabra «obj» de cada objeto y la palabra «trailer» de cada tabla.
        var iniciosDeObjeto = new BitArray(_datos.Length);
        var iniciosDeTabla = new BitArray(_datos.Length);
        var longitudesPorComprobar = new List<(int Numero, long Longitud)>();

        while (true)
        {
            SaltarBlancos();
            if (_posicion == _datos.Length)
                break;

            if (char.IsAsciiDigit((char)_datos[_posicion]))
            {
                var inicio = _posicion;
                _objetosLeidos[inicio] = true;
                var numero = LeerEnteroSuelto();
                LeerEnteroSuelto();
                SaltarBlancos();
                var inicioDeObj = _posicion;
                Exigir("obj");
                iniciosDeObjeto[inicioDeObj] = true;
                LeerObjeto(inicio, numero, longitudesPorComprobar);
                continue;
            }

            var inicioDePalabra = _posicion;
            switch (LeerPalabra())
            {
                case "xref":
                    _tablasLeidas[inicioDePalabra] = true;
                    iniciosDeTabla[LeerTablaDeReferencias()] = true;
                    break;
                case "startxref":
                    // La primera mitad de un archivo linealizado declara un cero.
                    if (LeerEnteroSuelto() is > 0 and var tabla)
                        Apuntar(_apuntadosComoTabla, tabla);
                    break;
                default:
                    throw new NoSeEntiendeException();
            }
        }

        // La longitud de un flujo puede estar en otro objeto, y ese objeto, repetido en otra revisión.
        if (longitudesPorComprobar.Exists(l => !_enteros.TryGetValue(l.Numero, out var valores)
                || !Cuadra(valores.Menor, l.Longitud) || !Cuadra(valores.Mayor, l.Longitud)))
            throw new NoSeEntiendeException();

        // En un PDF cifrado, lo que otro lector ve en un flujo de objetos no es lo que hay escrito en él.
        if (_cifrado && _conFlujosDeObjetos)
            throw new NoSeEntiendeException();

        if (!Llegan(_apuntadosComoObjeto, _objetosLeidos) || !Llegan(_apuntadosComoTabla, _tablasLeidas))
            throw new NoSeEntiendeException();

        if (HayOtra("obj"u8, iniciosDeObjeto, PuedeSeguirAUnNumero) || HayOtra("trailer"u8, iniciosDeTabla, EsPalabraSuelta))
            throw new NoSeEntiendeException();
    }

    private void LeerObjeto(int inicio, int numero, List<(int, long)> longitudesPorComprobar)
    {
        ContarObjeto();
        var valor = LeerValor(0);
        _alLeer(valor);
        AnotarEntero(numero, valor);

        SaltarBlancos();
        var palabra = LeerPalabra();
        if (palabra == "stream")
        {
            LeerFlujo(inicio, valor as Diccionario ?? throw new NoSeEntiendeException(), longitudesPorComprobar);
            SaltarBlancos();
            palabra = LeerPalabra();
        }

        if (palabra != "endobj")
            throw new NoSeEntiendeException();
    }

    private void AnotarEntero(int numero, object valor)
    {
        if (valor is not Simple { Entero: { } entero })
            return;
        var (menor, mayor) = _enteros.TryGetValue(numero, out var valores) ? valores : (entero, entero);
        _enteros[numero] = (Math.Min(menor, entero), Math.Max(mayor, entero));
    }

    private void LeerFlujo(int inicioDelObjeto, Diccionario diccionario, List<(int, long)> longitudesPorComprobar)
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
        Contar(longitud);

        // No se exige /Type: hay lectores que no lo miran.
        var esTabla = diccionario.Tiene("/W") || diccionario.De("/Type").Any(tipo => tipo is Nombre { Valor: "/XRef" });
        var esDeObjetos = diccionario.Tiene("/First") || diccionario.De("/Type").Any(tipo => tipo is Nombre { Valor: "/ObjStm" });
        if (!esTabla && !esDeObjetos)
            return;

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

        if (esTabla)
        {
            _tablasLeidas[inicioDelObjeto] = true;
            LeerTablaComprimida(diccionario, inicio, longitud);
        }

        if (!esDeObjetos)
            return;
        _conFlujosDeObjetos = true;

        if (Unico(diccionario, "/N") is not Simple { Entero: { } cuantos } || Unico(diccionario, "/First") is not Simple { Entero: { } primero }
            || diccionario.Tiene("/DecodeParms") || diccionario.Tiene("/DP") || diccionario.Tiene("/F"))
            throw new NoSeEntiendeException();

        var contenido = LeerDatos(diccionario, inicio, longitud);
        var interior = new LectorObjetosPdf(contenido, _alLeer, _maximoObjetos - _objetos, 0, _maximoPasosPorByte);
        interior.LeerFlujoDeObjetos(cuantos, primero, this);
        _objetos += interior._objetos;
        Contar(interior._pasos);
    }

    /// <summary>
    /// Cada objeto se lee desde la posición que declara la cabecera, que es la que usan los demás lectores. Tienen que ir en
    /// orden y sin solaparse: si no, uno podría empezar dentro de una cadena de otro. Entre ellos solo puede haber blancos.
    /// </summary>
    private void LeerFlujoDeObjetos(long cuantos, long primero, LectorObjetosPdf archivo)
    {
        if (cuantos < 0 || cuantos > _maximoObjetos || primero < 0 || primero > _datos.Length)
            throw new NoSeEntiendeException();

        var posiciones = new (int Numero, long Posicion)[cuantos];
        for (var i = 0; i < cuantos; i++)
            posiciones[i] = (LeerEnteroSuelto(), primero + LeerEnteroSuelto());

        IrA(primero);
        foreach (var (numero, posicion) in posiciones)
        {
            IrA(posicion);
            ContarObjeto();
            var valor = LeerValor(0);
            _alLeer(valor);
            archivo.AnotarEntero(numero, valor);
        }

        IrA(_datos.Length);

        void IrA(long posicion)
        {
            var fin = _posicion;
            SaltarBlancos();
            if (posicion < fin || posicion > _posicion)
                throw new NoSeEntiendeException();
            _posicion = (int)posicion;
        }
    }

    private byte[] LeerDatos(Diccionario diccionario, int inicio, int longitud)
    {
        var filtro = diccionario.Tiene("/Filter") ? Unico(diccionario, "/Filter") : null;
        if (filtro is Lista { Elementos: [var unico] })
            filtro = unico;
        return filtro switch
        {
            null => _datos[inicio..(inicio + longitud)],
            Nombre { Valor: "/FlateDecode" } => Descomprimir(inicio, longitud),
            _ => throw new NoSeEntiendeException(),
        };
    }

    private byte[] Descomprimir(int inicio, int longitud)
    {
        using var origen = new ZLibStream(new MemoryStream(_datos, inicio, longitud, writable: false), CompressionMode.Decompress);
        using var destino = new MemoryStream();
        var bloque = _bloque ??= new byte[81_920];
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
            if (_posicion < _datos.Length && !char.IsAsciiDigit((char)_datos[_posicion]))
            {
                var inicio = _posicion;
                Exigir("trailer");
                var diccionario = LeerValor(0) as Diccionario ?? throw new NoSeEntiendeException();
                _alLeer(diccionario);
                AnotarOtrasTablas(diccionario);
                return inicio;
            }

            LeerEnteroSuelto();
            var filas = LeerEnteroSuelto();
            SaltarBlancos();
            var siguiente = (long)_posicion;
            for (; filas > 0; filas--, siguiente += LongitudDeFila)
            {
                SaltarBlancos();
                if (_posicion != siguiente)
                    throw new NoSeEntiendeException();
                var posicion = LeerEnteroSuelto();
                var trasLaPosicion = _posicion;
                LeerEnteroSuelto();
                if (trasLaPosicion != siguiente + CifrasDePosicion || _posicion != siguiente + CifrasDePosicion + 1 + CifrasDeGeneracion)
                    throw new NoSeEntiendeException();
                SaltarBlancos();
                switch (LeerPalabra())
                {
                    case "n":
                        Apuntar(_apuntadosComoObjeto, posicion);
                        break;
                    case "f":
                        break;
                    default:
                        throw new NoSeEntiendeException();
                }
            }
        }
    }

    /// <summary>Una tabla comprimida lleva por fila el tipo, la posición y la generación, con los anchos que dice <c>/W</c>.</summary>
    private void LeerTablaComprimida(Diccionario diccionario, int inicio, int longitud)
    {
        AnotarOtrasTablas(diccionario);
        if (Unico(diccionario, "/W") is not Lista { Elementos: [Simple { Entero: { } tipo }, Simple { Entero: { } campo }, Simple { Entero: { } ultimo }] }
            || tipo > 7 || campo > 7 || ultimo > 7 || diccionario.Tiene("/DP") || diccionario.Tiene("/F"))
            throw new NoSeEntiendeException();

        var ancho = (int)(tipo + campo + ultimo);
        var filas = QuitarPredictor(diccionario, LeerDatos(diccionario, inicio, longitud), ancho);
        Contar(filas.Length);
        // Una fila a medias la completa algún lector con ceros. Sin comprimir, lo que sobra es el final de línea de «endstream».
        var sobrante = ancho == 0 ? filas.Length : filas.Length % ancho;
        if (sobrante > (diccionario.Tiene("/Filter") ? 0 : 2) || filas.AsSpan(filas.Length - sobrante).ContainsAnyExcept((byte)'\r', (byte)'\n'))
            throw new NoSeEntiendeException();
        for (var fila = 0; fila < filas.Length - sobrante; fila += ancho)
        {
            // Sin tipo, es una posición (ISO 32000-1, tabla 17).
            if (tipo == 0 || Numero(filas.AsSpan(fila, (int)tipo)) == 1)
                Apuntar(_apuntadosComoObjeto, Numero(filas.AsSpan(fila + (int)tipo, (int)campo)));
        }
    }

    private static long Numero(ReadOnlySpan<byte> cifras)
    {
        long numero = 0;
        foreach (var cifra in cifras)
            numero = (numero << 8) | cifra;
        return numero;
    }

    /// <summary>Las tablas comprimidas suelen guardar la diferencia de cada fila con la anterior (predictores de PNG).</summary>
    private static byte[] QuitarPredictor(Diccionario diccionario, byte[] datos, int ancho)
    {
        if (!diccionario.Tiene("/DecodeParms"))
            return datos;

        var parametros = Unico(diccionario, "/DecodeParms");
        if (parametros is Lista { Elementos: [var unico] })
            parametros = unico;
        if (parametros is not Diccionario claves || claves.Tiene("/Colors") || claves.Tiene("/BitsPerComponent"))
            throw new NoSeEntiendeException();
        if (!claves.Tiene("/Predictor") || Unico(claves, "/Predictor") is Simple { Entero: 1 })
            return datos;
        if (Unico(claves, "/Predictor") is not Simple { Entero: >= 10 and <= 15 }
            || Unico(claves, "/Columns") is not Simple { Entero: { } columnas } || columnas != ancho)
            throw new NoSeEntiendeException();

        // Sin filtro no hay predictor que valga para todos los lectores.
        if (!diccionario.Tiene("/Filter") || datos.Length % (ancho + 1) != 0)
            throw new NoSeEntiendeException();

        var filas = datos.Length / (ancho + 1);
        var limpios = new byte[filas * ancho];
        for (var fila = 0; fila < filas; fila++)
        {
            var filtro = datos[fila * (ancho + 1)];
            for (var i = 0; i < ancho; i++)
            {
                var destino = fila * ancho + i;
                var izquierda = i > 0 ? limpios[destino - 1] : 0;
                var arriba = fila > 0 ? limpios[destino - ancho] : 0;
                var diagonal = fila > 0 && i > 0 ? limpios[destino - ancho - 1] : 0;
                limpios[destino] = (byte)(datos[fila * (ancho + 1) + 1 + i] + filtro switch
                {
                    0 => 0,
                    1 => izquierda,
                    2 => arriba,
                    3 => (izquierda + arriba) / 2,
                    4 => Paeth(izquierda, arriba, diagonal),
                    _ => throw new NoSeEntiendeException(),
                });
            }
        }

        return limpios;
    }

    private static int Paeth(int izquierda, int arriba, int diagonal)
    {
        var estimado = izquierda + arriba - diagonal;
        var (a, b, c) = (Math.Abs(estimado - izquierda), Math.Abs(estimado - arriba), Math.Abs(estimado - diagonal));
        return a <= b && a <= c ? izquierda : b <= c ? arriba : diagonal;
    }

    private void AnotarOtrasTablas(Diccionario diccionario)
    {
        foreach (var valor in diccionario.De("/Prev").Concat(diccionario.De("/XRefStm")))
            Apuntar(_apuntadosComoTabla, valor is Simple { Entero: { } posicion } ? posicion : throw new NoSeEntiendeException());
    }

    /// <summary>Fuera del archivo no hay nada que leer.</summary>
    private void Apuntar(BitArray apuntados, long posicion)
    {
        if (posicion < _datos.Length)
            apuntados[(int)posicion] = true;
    }

    /// <summary>
    /// Si desde cada posición apuntada lo primero que se lee es uno de los que ya se han leído; puede haber antes blancos y
    /// comentarios. Se recorre el archivo una sola vez, de atrás adelante: adónde se llega desde una posición depende solo de
    /// lo que hay detrás.
    /// </summary>
    private bool Llegan(BitArray apuntados, BitArray leidos)
    {
        Contar(_datos.Length);
        const int aNingunSitio = -1;
        var (finDeLinea, trasLaLinea, desdeLaSiguiente) = (_datos.Length, _datos.Length, _datos.Length);
        for (var posicion = _datos.Length - 1; posicion >= 0; posicion--)
        {
            var valor = _datos[posicion];
            var llega = valor switch
            {
                (byte)'%' => finDeLinea - posicion > LongitudMaximaComentario ? aNingunSitio : trasLaLinea,
                _ when EsBlanco(valor) => desdeLaSiguiente,
                _ => posicion,
            };
            if (valor is (byte)'\r' or (byte)'\n')
                (finDeLinea, trasLaLinea) = (posicion, llega);
            if (apuntados[posicion] && (llega < 0 || llega == _datos.Length || !leidos[llega]))
                return false;
            desdeLaSiguiente = llega;
        }

        return true;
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
        var inicio = _posicion;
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

        Contar(_posicion - inicio);
        return nombre.ToString();
    }

    private string LeerCadena()
    {
        var inicio = _posicion;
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
                    Contar(_posicion - inicio);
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
        var inicio = _posicion;
        var texto = new StringBuilder();
        var pendiente = -1;
        for (_posicion++; _posicion < _datos.Length; _posicion++)
        {
            var c = _datos[_posicion];
            if (c == '>')
            {
                _posicion++;
                Contar(_posicion - inicio);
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
        Contar(_posicion - inicio);
        return _posicion - inicio is > 0 and <= 64
            ? Encoding.Latin1.GetString(_datos, inicio, _posicion - inicio)
            : throw new NoSeEntiendeException();
    }

    private void SaltarBlancos()
    {
        var principio = _posicion;
        while (_posicion < _datos.Length)
        {
            if (EsBlanco(_datos[_posicion]))
            {
                _posicion++;
                continue;
            }

            if (_datos[_posicion] != '%')
                break;

            var inicio = _posicion;
            while (_posicion < _datos.Length && _datos[_posicion] is not ((byte)'\r' or (byte)'\n'))
                _posicion++;
            if (_posicion - inicio > LongitudMaximaComentario)
                throw new NoSeEntiendeException();
        }

        Contar(_posicion - principio + 1);
    }

    /// <summary>Si la palabra aparece, donde <paramref name="cuenta"/> diga que importa, en un sitio que no se ha leído como tal.</summary>
    private bool HayOtra(ReadOnlySpan<byte> palabra, BitArray conocidas, Func<int, bool> cuenta)
    {
        Contar(_datos.Length);
        for (var desde = 0; ;)
        {
            var relativo = _datos.AsSpan(desde).IndexOf(palabra);
            if (relativo < 0)
                return false;
            var posicion = desde + relativo;
            desde = posicion + palabra.Length;
            if (!conocidas[posicion] && cuenta(posicion))
                return true;
        }
    }

    /// <summary>
    /// Si es la palabra <c>obj</c> (no «objeto») y lo de antes puede ser «N G» para algún lector: dos números, separados o no
    /// (pdf.js lee dos en «91+0» y admite «0e0»), o un salto de línea tras el que podría acabar un comentario. No basta un blanco
    /// o una cifra sueltos: en los datos de una imagen grande salen por azar.
    /// </summary>
    private bool PuedeSeguirAUnNumero(int posicion)
    {
        if (posicion + 3 < _datos.Length && char.IsAsciiLetter((char)_datos[posicion + 3]))
            return false;

        var i = posicion - 1;
        for (; i >= 0 && EsBlancoParaAlguno(_datos[i]); i--)
            if (_datos[i] is (byte)'\r' or (byte)'\n')
                return true;

        var fin = i;
        Contar(posicion - i);
        while (i >= 0 && (char.IsAsciiDigit((char)_datos[i]) || _datos[i] is (byte)'.' or (byte)'-' or (byte)'+' or (byte)'e' or (byte)'E'))
            i--;
        Contar(fin - i);
        return fin - i >= 2 || (fin - i == 1 && i >= 0 && EsBlancoParaAlguno(_datos[i]));
    }

    /// <summary>Si no es un trozo de otra palabra: ni pdfium ni pdf.js la encuentran en «semitrailer».</summary>
    private bool EsPalabraSuelta(int posicion) =>
        !(posicion > 0 && char.IsAsciiLetter((char)_datos[posicion - 1]))
        && !(posicion + "trailer".Length < _datos.Length && char.IsAsciiLetter((char)_datos[posicion + "trailer".Length]));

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
