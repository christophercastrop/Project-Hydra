using System.Globalization;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using static CaeManager.Infrastructure.HerramientasPdf.ProtocoloLecturaPdf;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Lo que va y viene del proceso aparte al medir, leer y rellenar el PDF de una plantilla, componer un formulario de
/// Centro, estampar una firma en campo y convertir páginas en imagen, con el formato y las reglas de
/// <see cref="ProtocoloLecturaPdf"/>. Rellenar, componer, estampar y convertir llevan dos bloques en la petición: el PDF y sus
/// parámetros.
/// </summary>
internal static class ProtocoloPlantillaPdf
{
    /// <summary>Por página: ancho y alto.</summary>
    public const int MaximoBytesMedidas = 1 + 4 + (16 * MaximoPaginas);

    /// <summary>Cada campo ocupa 36 bytes, la longitud de su nombre y el nombre.</summary>
    public const int MaximoBytesCampos = 16 * 1024 * 1024;

    /// <summary>El original pesa como mucho 10 MB y rellenarlo añade poco: la fuente, los textos y las imágenes de los elementos.</summary>
    public const int MaximoBytesRelleno = 64 * 1024 * 1024;

    /// <summary>
    /// Una página ruidosa (un plano escaneado) puede pasar de 50 MB en PNG. El proceso no empieza otra al pasar de
    /// <see cref="ProcesoHerramientasPdf.BytesPorVuelta"/> ni añade la que haría pasar de aquí: esto solo lo supera una sola.
    /// </summary>
    public const int MaximoBytesPaginas = 96 * 1024 * 1024;

    /// <summary>Ninguna pantalla pide una vista más ancha; el tope de cada imagen lo pone el conversor.</summary>
    public const int MaximoAnchoPixeles = 10_000;

    private const int MaximoElementos = 100_000;

    private static ReadOnlySpan<byte> CabeceraPng => [0x89, (byte)'P', (byte)'N', (byte)'G'];

    internal static readonly string[] CodigosPlantilla = [ErroresPlantillaPdf.ArchivoNoValido, ErroresPlantillaPdf.CamposInexistentes];

    internal const string FalloConversion = "Rasterizador.FalloConversion";

    internal const string PaginaDemasiadoGrande = "Rasterizador.PaginaDemasiadoGrande";

    internal static readonly string[] CodigosPagina = [FalloConversion, PaginaDemasiadoGrande];

    internal static string MensajeDePlantilla(string codigo) => codigo switch
    {
        ErroresPlantillaPdf.CamposInexistentes => "El PDF de esta plantilla no tiene todos los campos configurados.",
        ErroresPlantillaPdf.TiempoAgotado => ErroresPlantillaPdf.MensajeTiempoAgotado,
        _ => ErroresPlantillaPdf.MensajeArchivoNoValido,
    };

    internal static string MensajeDePagina(string codigo) =>
        codigo == PaginaDemasiadoGrande
            ? "Una página de este documento es demasiado grande para convertirla."
            : "No pudimos convertir las páginas de este documento.";

    public static void EscribirMedidas(Stream destino, Result<IReadOnlyList<TamanoPaginaPdf>> resultado) =>
        Escribir(destino, resultado, CodigosPlantilla, (escritor, paginas) =>
        {
            escritor.Entero(paginas.Count);
            foreach (var pagina in paginas)
            {
                escritor.Decimal(pagina.AnchoPuntos);
                escritor.Decimal(pagina.AltoPuntos);
            }
        });

    public static Result<IReadOnlyList<TamanoPaginaPdf>>? LeerMedidas(ReadOnlyMemory<byte> respuesta) =>
        Leer<IReadOnlyList<TamanoPaginaPdf>>(respuesta, CodigosPlantilla, (ref Lector lector) =>
        {
            var paginas = new TamanoPaginaPdf[lector.Entero(1, MaximoPaginas)];
            for (var i = 0; i < paginas.Length && lector.Cuadra; i++)
            {
                paginas[i] = new TamanoPaginaPdf(lector.Decimal(), lector.Decimal());
                // Van a los estilos del editor: un tamaño que no es un número no se pinta.
                if (!double.IsFinite(paginas[i].AnchoPuntos) || !double.IsFinite(paginas[i].AltoPuntos))
                    lector.NoCuadra();
            }

            return paginas;
        }, MensajeDePlantilla);

    public static void EscribirCampos(Stream destino, Result<IReadOnlyList<CampoAcroFormDetectado>> resultado) =>
        Escribir(destino, resultado, CodigosPlantilla, (escritor, campos) =>
        {
            escritor.Entero(campos.Count);
            foreach (var campo in campos)
            {
                escritor.Cadena(campo.NombreCampo);
                escritor.Entero(campo.Pagina);
                escritor.Decimal(campo.X);
                escritor.Decimal(campo.Y);
                escritor.Decimal(campo.Ancho);
                escritor.Decimal(campo.Alto);
            }
        });

    public static Result<IReadOnlyList<CampoAcroFormDetectado>>? LeerCampos(ReadOnlyMemory<byte> respuesta) =>
        Leer<IReadOnlyList<CampoAcroFormDetectado>>(respuesta, CodigosPlantilla, (ref Lector lector) =>
        {
            var numero = lector.Entero(0, MaximoElementos);
            var campos = new List<CampoAcroFormDetectado>();
            for (var i = 0; i < numero && lector.Cuadra; i++)
            {
                var campo = new CampoAcroFormDetectado(lector.Cadena(), lector.Entero(1, MaximoPaginas),
                    lector.Decimal(), lector.Decimal(), lector.Decimal(), lector.Decimal());
                if (!double.IsFinite(campo.X) || !double.IsFinite(campo.Y) || !double.IsFinite(campo.Ancho) || !double.IsFinite(campo.Alto))
                    lector.NoCuadra();
                campos.Add(campo);
            }

            return campos;
        }, MensajeDePlantilla);

    public static byte[] ParametrosRelleno(FormatoOrigenPlantilla formato, IReadOnlyList<ElementoRellenoPlantilla> elementos)
    {
        using var bloque = new MemoryStream();
        var escritor = new Escritor(bloque);
        escritor.Entero((int)formato);
        EscribirElementos(escritor, elementos);
        return bloque.ToArray();
    }

    private static void EscribirElementos(Escritor escritor, IReadOnlyList<ElementoRellenoPlantilla> elementos)
    {
        escritor.Entero(elementos.Count);
        foreach (var elemento in elementos)
        {
            escritor.Entero((int)elemento.Tipo);
            escritor.CadenaONada(elemento.NombreCampoAcroForm);
            escritor.Entero(elemento.Pagina);
            escritor.Decimal(elemento.X);
            escritor.Decimal(elemento.Y);
            escritor.Decimal(elemento.Ancho);
            escritor.Decimal(elemento.Alto);
            escritor.CadenaONada(elemento.Valor);
            escritor.Entero(elemento.ValorImagen?.Length ?? -1);
            escritor.Bytes(elemento.ValorImagen ?? []);
            escritor.Bytes(elemento.ElementoId.ToByteArray());
        }
    }

    /// <returns><c>null</c> si el bloque no cuadra.</returns>
    public static (FormatoOrigenPlantilla Formato, IReadOnlyList<ElementoRellenoPlantilla> Elementos)? LeerParametrosRelleno(byte[] bloque)
    {
        var lector = new Lector(bloque);
        var formato = (FormatoOrigenPlantilla)lector.Entero(0, int.MaxValue);
        var elementos = LeerElementos(ref lector);
        return lector.HaTerminado ? (formato, elementos) : null;
    }

    private static List<ElementoRellenoPlantilla> LeerElementos(ref Lector lector)
    {
        var numero = lector.Entero(0, MaximoElementos);
        var elementos = new List<ElementoRellenoPlantilla>();
        for (var i = 0; i < numero && lector.Cuadra; i++)
        {
            var tipo = (TipoElementoPlantilla)lector.Entero(0, int.MaxValue);
            var campo = lector.CadenaONada();
            var pagina = lector.Entero(int.MinValue, int.MaxValue);
            var (x, y, ancho, alto) = (lector.Decimal(), lector.Decimal(), lector.Decimal(), lector.Decimal());
            var valor = lector.CadenaONada();
            var bytesImagen = lector.Entero(-1, int.MaxValue);
            var imagen = bytesImagen < 0 ? null : lector.Bytes(bytesImagen);
            elementos.Add(new ElementoRellenoPlantilla(tipo, campo, pagina, x, y, ancho, alto, valor, imagen, lector.Id()));
        }

        return elementos;
    }

    public static void EscribirRelleno(Stream destino, Result<ResultadoRellenoPlantilla> resultado) =>
        Escribir(destino, resultado, CodigosPlantilla, EscribirRellenado);

    private static void EscribirRellenado(Escritor escritor, ResultadoRellenoPlantilla relleno)
    {
        escritor.Entero(relleno.ValoresNoReconocidos.Count);
        foreach (var aviso in relleno.ValoresNoReconocidos)
        {
            escritor.Bytes(aviso.ElementoId.ToByteArray());
            escritor.CadenaONada(aviso.ValorRecibido);
            escritor.Entero(aviso.OpcionesDisponibles.Count);
            foreach (var opcion in aviso.OpcionesDisponibles)
                escritor.Cadena(opcion);
        }

        escritor.Entero(relleno.Pdf.Length);
        escritor.Bytes(relleno.Pdf);
    }

    public static Result<ResultadoRellenoPlantilla>? LeerRelleno(ReadOnlyMemory<byte> respuesta) =>
        Leer(respuesta, CodigosPlantilla, LeerRellenado, MensajeDePlantilla);

    private static ResultadoRellenoPlantilla LeerRellenado(ref Lector lector)
    {
        var numero = lector.Entero(0, MaximoElementos);
        var avisos = new List<AvisoValorNoReconocido>();
        for (var i = 0; i < numero && lector.Cuadra; i++)
        {
            var id = lector.Id();
            var valor = lector.CadenaONada();
            var cuantas = lector.Entero(0, MaximoElementos);
            var opciones = new List<string>();
            for (var j = 0; j < cuantas && lector.Cuadra; j++)
                opciones.Add(lector.Cadena());
            avisos.Add(new AvisoValorNoReconocido(id, valor, opciones));
        }

        return new ResultadoRellenoPlantilla(LeerPdf(ref lector, MaximoBytesRelleno), avisos);
    }

    private static byte[] LeerPdf(ref Lector lector, int maximo)
    {
        var pdf = lector.Bytes(lector.Entero(1, maximo));
        if (!pdf.AsSpan().StartsWith(ProtocoloProcesoHerramientasPdf.CabeceraPdf))
            lector.NoCuadra();
        return pdf;
    }

    /// <param name="Copias">Los elementos de cada copia.</param>
    internal sealed record Formulario(FormatoOrigenPlantilla Formato, IReadOnlyList<IReadOnlyList<ElementoRellenoPlantilla>> Copias,
        IReadOnlySet<Guid> Abiertos, int? PaginaTabla, int Repeticiones);

    public static byte[] ParametrosFormulario(Formulario formulario)
    {
        using var bloque = new MemoryStream();
        var escritor = new Escritor(bloque);
        escritor.Entero((int)formulario.Formato);
        // Las páginas se cuentan desde 1: el 0 es que no hay tabla.
        escritor.Entero(formulario.PaginaTabla ?? 0);
        escritor.Entero(formulario.Repeticiones);
        escritor.Entero(formulario.Abiertos.Count);
        foreach (var id in formulario.Abiertos)
            escritor.Bytes(id.ToByteArray());
        escritor.Entero(formulario.Copias.Count);
        foreach (var elementos in formulario.Copias)
            EscribirElementos(escritor, elementos);
        return bloque.ToArray();
    }

    /// <returns><c>null</c> si el bloque no cuadra.</returns>
    public static Formulario? LeerParametrosFormulario(byte[] bloque)
    {
        var lector = new Lector(bloque);
        var formato = (FormatoOrigenPlantilla)lector.Entero(0, int.MaxValue);
        var pagina = lector.Entero(0, int.MaxValue);
        var repeticiones = lector.Entero(1, MaximoPaginas);
        var abiertos = new HashSet<Guid>();
        for (var i = lector.Entero(0, MaximoElementos); i > 0 && lector.Cuadra; i--)
            abiertos.Add(lector.Id());
        var copias = new List<IReadOnlyList<ElementoRellenoPlantilla>>();
        for (var i = lector.Entero(1, MaximoPaginas); i > 0 && lector.Cuadra; i--)
            copias.Add(LeerElementos(ref lector));
        return lector.HaTerminado ? new(formato, copias, abiertos, pagina == 0 ? null : pagina, repeticiones) : null;
    }

    public static void EscribirFormularios(Stream destino, Result<IReadOnlyList<ResultadoRellenoPlantilla>> resultado) =>
        Escribir(destino, resultado, CodigosPlantilla, (escritor, copias) =>
        {
            escritor.Entero(copias.Count);
            foreach (var copia in copias)
                EscribirRellenado(escritor, copia);
        });

    /// <param name="pedidas">Cuántas se pidieron: la respuesta trae al menos una y no más que esas.</param>
    public static Result<IReadOnlyList<ResultadoRellenoPlantilla>>? LeerFormularios(ReadOnlyMemory<byte> respuesta, int pedidas) =>
        Leer<IReadOnlyList<ResultadoRellenoPlantilla>>(respuesta, CodigosPlantilla, (ref Lector lector) =>
        {
            var copias = new List<ResultadoRellenoPlantilla>();
            for (var i = lector.Entero(1, pedidas); i > 0 && lector.Cuadra; i--)
                copias.Add(LeerRellenado(ref lector));
            return copias;
        }, MensajeDePlantilla);

    internal sealed record Firma(byte[] FirmaPng, byte[]? SelloPng, string FirmanteNombre, string FirmanteRol, DateTime FirmadoEnUtc, string? Ubicacion);

    /// <summary>El original, que al reescribirse puede crecer, y la página de la constancia con sus imágenes sin comprimir.</summary>
    public static int MaximoBytesFirmado(int bytesOriginal) => (int)Math.Min(int.MaxValue / 2, (2L * bytesOriginal) + MaximoBytesRelleno);

    public static byte[] ParametrosFirma(Firma firma)
    {
        using var bloque = new MemoryStream();
        var escritor = new Escritor(bloque);
        escritor.Entero(firma.FirmaPng.Length);
        escritor.Bytes(firma.FirmaPng);
        escritor.Entero(firma.SelloPng?.Length ?? -1);
        escritor.Bytes(firma.SelloPng ?? []);
        escritor.Cadena(firma.FirmanteNombre);
        escritor.Cadena(firma.FirmanteRol);
        escritor.Cadena(firma.FirmadoEnUtc.ToString("O", CultureInfo.InvariantCulture));
        escritor.CadenaONada(firma.Ubicacion);
        return bloque.ToArray();
    }

    /// <returns><c>null</c> si el bloque no cuadra.</returns>
    public static Firma? LeerParametrosFirma(byte[] bloque)
    {
        var lector = new Lector(bloque);
        var trazo = lector.Bytes(lector.Entero(0, int.MaxValue));
        var bytesSello = lector.Entero(-1, int.MaxValue);
        var sello = bytesSello < 0 ? null : lector.Bytes(bytesSello);
        var (nombre, rol, fecha, ubicacion) = (lector.Cadena(), lector.Cadena(), lector.Cadena(), lector.CadenaONada());
        return lector.HaTerminado
            && DateTime.TryParseExact(fecha, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var firmadoEnUtc)
            ? new(trazo, sello, nombre, rol, firmadoEnUtc, ubicacion) : null;
    }

    public static void EscribirFirmado(Stream destino, Result<byte[]> resultado) =>
        Escribir(destino, resultado, CodigosPlantilla, (escritor, pdf) =>
        {
            escritor.Entero(pdf.Length);
            escritor.Bytes(pdf);
        });

    public static Result<byte[]>? LeerFirmado(ReadOnlyMemory<byte> respuesta, int maximo) =>
        Leer(respuesta, CodigosPlantilla, (ref Lector lector) => LeerPdf(ref lector, maximo), MensajeDePlantilla);

    public static byte[] ParametrosRasterizado(IReadOnlyList<int> indices, int? anchoPixeles)
    {
        using var bloque = new MemoryStream();
        var escritor = new Escritor(bloque);
        escritor.Entero(anchoPixeles ?? 0);
        escritor.Entero(indices.Count);
        foreach (var indice in indices)
            escritor.Entero(indice);
        return bloque.ToArray();
    }

    /// <returns><c>null</c> si el bloque no cuadra.</returns>
    public static (IReadOnlyList<int> Indices, int? AnchoPixeles)? LeerParametrosRasterizado(byte[] bloque)
    {
        var lector = new Lector(bloque);
        var ancho = lector.Entero(0, MaximoAnchoPixeles);
        var indices = new int[lector.Entero(1, MaximoPaginas)];
        for (var i = 0; i < indices.Length; i++)
            indices[i] = lector.Entero(0, int.MaxValue);
        return lector.HaTerminado ? (indices, ancho == 0 ? null : ancho) : null;
    }

    public static void EscribirPaginas(Stream destino, IReadOnlyList<Result<byte[]>> paginas) =>
        Escribir(destino, Result.Exito(paginas), CodigosPagina, (escritor, valor) =>
        {
            escritor.Entero(valor.Count);
            foreach (var pagina in valor)
            {
                if (pagina.EsFallido)
                {
                    escritor.Entero(-1 - Math.Max(0, Array.IndexOf(CodigosPagina, pagina.Error.Codigo)));
                    continue;
                }

                escritor.Entero(pagina.Valor.Length);
                escritor.Bytes(pagina.Valor);
            }
        });

    /// <param name="pedidas">Cuántas se pidieron: la respuesta trae al menos una y no más que esas.</param>
    public static Result<IReadOnlyList<Result<byte[]>>>? LeerPaginas(ReadOnlyMemory<byte> respuesta, int pedidas) =>
        Leer<IReadOnlyList<Result<byte[]>>>(respuesta, CodigosPagina, (ref Lector lector) =>
        {
            var paginas = new List<Result<byte[]>>();
            var numero = lector.Entero(1, pedidas);
            for (var i = 0; i < numero && lector.Cuadra; i++)
            {
                var longitud = lector.Entero(-CodigosPagina.Length, MaximoBytesPaginas);
                if (longitud < 0)
                {
                    var codigo = CodigosPagina[-1 - longitud];
                    paginas.Add(Result.Fallo<byte[]>(Error.Crear(codigo, MensajeDePagina(codigo))));
                    continue;
                }

                var png = lector.Bytes(longitud);
                // Va a un <img> y al proveedor de OCR: solo se entrega lo que empieza como un PNG.
                if (!png.AsSpan().StartsWith(CabeceraPng))
                    lector.NoCuadra();
                paginas.Add(Result.Exito(png));
            }

            return paginas;
        }, MensajeDePagina);
}
