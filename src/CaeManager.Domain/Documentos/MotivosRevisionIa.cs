namespace CaeManager.Domain.Documentos;

/// <summary>
/// Catálogo de las alertas deterministas que pueden figurar en <see cref="RevisionIaDocumento.Motivo"/>: lo que una
/// regla, sin el modelo, afirma contra el documento. Una revisión con alerta no se acepta en bloque (el servidor la
/// rechaza, ver <c>AplicarDeteccionIaDocumentoCommand.SoloSinAlertaDeterminista</c>). La aceptación individual conserva
/// el control de concurrencia desde la lectura del comando, pero no acredita qué motivo vio la persona en pantalla.
///
/// <b>Alerta de titular y motivos que sacan del bloque</b> (decisión de Chris, 2026-12-06, paso 2). El nombre leído que
/// no es el del Trabajador (<see cref="TitularNoCoincide"/>) o que no se leyó (<see cref="TitularNoLeido"/>; ver
/// <see cref="CotejoTitularDocumento"/>), el tipo que no coincide o que no se leyó (<see cref="TipoNoLeido"/>), la fecha
/// introducida que no coincide y la falta de evidencia de firma son alertas: la lectura se acepta de una en una.
///
/// <b>Documentos de Trabajador sin cotejo.</b> Una revisión de un Documento de Trabajador entra en bloque solo si su motivo
/// lleva <see cref="TitularCotejado"/>, que la verificación escribe cuando el nombre leído es el del Trabajador. Las
/// revisiones anteriores al cotejo no lo llevan y siguen fuera del bloque
/// (<c>CodigosRevisionIa.CodigoTitularSinCotejarARevisarIndividualmente</c>). Que el motivo no traiga alerta no hace
/// aceptable en bloque un Documento de Trabajador: hace falta además la marca. Es una marca positiva, y es seguro por lo
/// mismo que las alertas: el motivo lo compone el servidor, y ni el nombre leído ni ningún otro texto del modelo entran
/// en él. Si el recorte se la lleva, la revisión queda fuera del bloque (falla cerrado).
///
/// <b>Por qué se decide sobre el texto de <see cref="RevisionIaDocumento.Motivo"/>.</b> La revisión no tiene una columna
/// estructurada para esto y añadirla exige migración; mientras tanto, el motivo es el único dato persistido. Es seguro
/// porque el motivo lo compone el servidor con este catálogo: la respuesta del modelo no entra en él y, del documento,
/// solo el CIF que extrae el parser determinista, acotado por su patrón. Un texto del documento no puede quitar una alerta.
/// Dos condiciones lo sostienen: quien escribe un motivo de alerta usa este catálogo, y las alertas van delante de los
/// demás motivos para que el recorte a <see cref="RevisionIaDocumento.LongitudMaximaMotivo"/> no se las lleve.
///
/// <b>Revisiones pendientes anteriores a esta regla.</b> Se reconocen las que ya llevan estos textos, que no cambiaron al
/// pasar al catálogo. No las de lectura parcial: se crearon sin esa marca y no hay backfill, así que el motivo no las
/// saca del bloque hasta que se reprocesen. En la práctica tampoco entran: la lectura parcial solo la calcula la
/// verificación de Documentos de Trabajador, y esas revisiones antiguas no llevan <see cref="TitularCotejado"/>.
/// Cambiar el texto de una alerta deja de reconocer las pendientes con el texto antiguo; por eso los literales
/// persistidos están fijados a mano en <c>MotivosRevisionIaTests</c>.
/// </summary>
public static class MotivosRevisionIa
{
    public const string SinContraste = "No se pudo contrastar la lectura automática con el texto del documento";
    public const string TextoDirigidoAlLector = "El documento contiene texto dirigido al sistema de lectura automática (posible manipulación)";
    public const string NoAptoORestriccion = "El documento menciona «no apto» o una restricción: lo tiene que decidir una persona";
    public const string FechaEmisionNoEscrita = "La fecha de emisión que dice haber leído la IA no aparece escrita en el documento";
    public const string FirmaNoCuadraConElContenido = "La firma digital no cuadra con el contenido: el documento fue alterado después de firmarse.";
    public const string CertificadoEnNegativo = "El certificado está emitido EN NEGATIVO — declara que la empresa no está al corriente.";
    private const string DetalleIdentidadFiscalAmbigua = "varios identificadores fiscales y se debe comprobar a qué Empresa corresponde el documento";
    public const string IdentidadFiscalAmbigua = "Hay " + DetalleIdentidadFiscalAmbigua + ".";
    // La lista de campos y las revisiones ya guardadas usan la variante en minúscula.
    public const string IdentidadFiscalAmbiguaEnLista = "hay " + DetalleIdentidadFiscalAmbigua;
    public const string TitularNoCoincide = "El nombre leído en el documento no es el del Trabajador";
    public const string TitularNoLeido = "No se leyó en el documento el nombre de la persona a la que se refiere";

    /// <summary>Mismos textos que antes de ser alertas: las revisiones pendientes que ya los llevan también se reconocen.</summary>
    public const string TipoNoCoincide = "El tipo detectado no coincide con el nombre ni los alias del tipo de documento";
    public const string FechaIntroducidaNoCoincide = "La fecha de emisión introducida no coincide con la detectada en el documento";
    public const string SinEvidenciaDeFirma = "No hay evidencia de firma en el documento";

    /// <summary>
    /// El tipo no leído, igual que el nombre no leído: no hay con qué cotejar el tipo del catálogo y la lectura no puede
    /// entrar en bloque. Solo lo escribe la verificación de Documentos de Trabajador (<c>VerificacionIaDocumentoService</c>),
    /// así que no saca del bloque a ningún Documento de Empresa ni de Vehículo.
    /// </summary>
    public const string TipoNoLeido = "No se pudo determinar el tipo real del documento";

    /// <summary>No es una alerta: la marca de que el nombre leído es el del Trabajador (ver el resumen de la clase).</summary>
    public const string TitularCotejado = "El nombre leído en el documento es el del Trabajador";

    private const string MarcaLecturaParcial = "Lectura parcial:";
    private const string InicioCif = "El CIF del documento (";
    private const string MarcaCifNoCoincide = ") no coincide con el del propietario (";

    /// <summary>Los textos cuya presencia en el motivo hace de la revisión una con alerta determinista.</summary>
    public static IReadOnlyList<string> Alertas { get; } =
    [
        SinContraste,
        TextoDirigidoAlLector,
        NoAptoORestriccion,
        FechaEmisionNoEscrita,
        FirmaNoCuadraConElContenido,
        CertificadoEnNegativo,
        IdentidadFiscalAmbigua,
        IdentidadFiscalAmbiguaEnLista,
        MarcaCifNoCoincide,
        MarcaLecturaParcial,
        TitularNoCoincide,
        TitularNoLeido,
        TipoNoCoincide,
        TipoNoLeido,
        FechaIntroducidaNoCoincide,
        SinEvidenciaDeFirma,
    ];

    public static bool ContieneTitularCotejado(string motivo) => motivo.Contains(TitularCotejado, StringComparison.Ordinal);

    /// <summary>El documento oficial identifica a otra empresa: la marca es la parte fija del texto, sin los dos CIF.</summary>
    public static string CifNoCoincideConElPropietario(string cifDocumento, string cifPropietario) =>
        $"{InicioCif}{cifDocumento}{MarcaCifNoCoincide}{cifPropietario}).";

    /// <summary>La lectura no llegó a todas las páginas: el contraste tampoco, porque solo mira el texto leído.</summary>
    public static string LecturaParcial(int paginasSinLeer) =>
        $"{MarcaLecturaParcial} {paginasSinLeer} página(s) sin leer; un «no apto», una restricción o un dato que figure solo en ellas no se habrá detectado";

    public static bool ContieneAlerta(string motivo) =>
        Alertas.Any(alerta => motivo.Contains(alerta, StringComparison.Ordinal));

    // Al combinar lecturas, conservar las alertas antes de gastar espacio en el resto del motivo.
    internal static IEnumerable<string> ExtraerAlertas(string motivo)
    {
        foreach (var alerta in Alertas)
        {
            var inicio = motivo.IndexOf(alerta, StringComparison.Ordinal);
            if (inicio < 0) continue;

            if (alerta == MarcaLecturaParcial)
            {
                var fin = motivo.IndexOf("; ", inicio + alerta.Length, StringComparison.Ordinal);
                // La explicación de la lectura parcial contiene su propio punto y coma.
                if (fin >= 0) fin = motivo.IndexOf("; ", fin + 2, StringComparison.Ordinal);
                yield return motivo[inicio..(fin < 0 ? motivo.Length : fin)];
            }
            else if (alerta == MarcaCifNoCoincide)
            {
                var desde = motivo.LastIndexOf(InicioCif, inicio, StringComparison.Ordinal);
                var hasta = motivo.IndexOf(").", inicio + alerta.Length, StringComparison.Ordinal);
                yield return motivo[(desde < 0 ? inicio : desde)..(hasta < 0 ? motivo.Length : hasta + 2)];
            }
            else
                yield return alerta;
        }
    }
}
