using CaeManager.Domain.Common;

namespace CaeManager.Domain.Empresas;

/// <summary>
/// Empresa propia o contraparte del Tenant propietario. La posición que ocupa en cada
/// Relación Empresarial no constituye un tipo permanente de Empresa.
/// </summary>
public class Empresa : EntidadBase
{
    public const int LongitudMaximaCampoFicha = 200;
    public const int LongitudMaximaTelefonoFicha = 50;
    public const int LongitudMaximaCorreoFicha = 254;

    /// <summary>Los dos canales de firma de documentos que admite la ficha de Empresa 360.</summary>
    public const string CanalFirmaDocuSign = "DocuSign";
    public const string CanalFirmaPorCorreo = "Por correo";

    public string? CanalFirmaDocumentos { get; private set; }
    public bool? SelloCustodiadoPorOperadorCae { get; private set; }
    public string? FirmanteDocumentos { get; private set; }
    public string? ModalidadOrganizacionPreventiva { get; private set; }
    public string? OrganizacionSpa { get; private set; }
    public string? ContactoSpaNombre { get; private set; }
    public string? ContactoSpaTelefono { get; private set; }
    public string? ContactoSpaCorreo { get; private set; }
    public string? Mutua { get; private set; }
    public string? ContactoFormacionNombre { get; private set; }
    public string? ContactoFormacionTelefono { get; private set; }
    public string? ContactoFormacionCorreo { get; private set; }
    public string? TecnicoPrlNombre { get; private set; }
    public string? TecnicoPrlTelefono { get; private set; }
    public string? TecnicoPrlCorreo { get; private set; }

    public const int LongitudMaximaRazonSocial = 200;
    public const int LongitudCif = 9;
    public const int LongitudMaximaCnae = 10;
    public const int LongitudMaximaConvenioAplicable = 300;

    /// <summary>Deuda transitoria de F3 — mismo límite que tenía Cliente.Notas.</summary>
    public const int LongitudMaximaNotas = 2000;

    /// <summary>
    /// Un único mensaje para los siete sitios que rechazaban la identificación
    /// fiscal con su propia copia de "El CIF no es válido." — el dominio y los
    /// seis validadores de Application. Nombra los tres documentos admitidos
    /// porque si no, un autónomo que teclea su DNI correcto lee que su "CIF"
    /// no vale y no tiene forma de saber que sí se acepta.
    /// </summary>
    public const string MensajeIdentificacionFiscalInvalida =
        "La identificación fiscal no es válida: se admite el CIF de una empresa, o el DNI o NIE de un autónomo.";

    public string RazonSocial { get; private set; } = string.Empty;

    /// <summary>
    /// Identificación fiscal de la Empresa. Admite el CIF de una persona
    /// jurídica y también el DNI o el NIE de una persona física, porque un
    /// autónomo es una Empresa sin más identificador que el suyo propio y
    /// exigirle un CIF le impedía darse de alta. Los tres se validan con el
    /// dígito de control español (<see cref="ValidadorIdentificacion.EsIdentificacionFiscalValida"/>);
    /// el nombre <c>Cif</c> se conserva por sus consumidores, no porque el
    /// campo siga siendo solo un CIF.
    /// <para>
    /// Decisión de producto (2026-10-26): la identificación fiscal de una Empresa es
    /// obligatoria. Las altas y ediciones de Empresa, Cliente y Subcontrata la exigen
    /// en sus Commands (alta y edición); sin ella no se puede emitir un F-22 válido —
    /// va en cabecera y en la cláusula RGPD (Escenario 2,
    /// Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 2). Esta propiedad sigue
    /// siendo anulable en el modelo porque hay Empresas ya creadas (sembradas o
    /// importadas) sin ella, y la importación masiva crea Empresas con solo la razón
    /// social: esas fichas no se pueden editar hasta completarla.
    /// </para>
    /// </summary>
    public string? Cif { get; private set; }

    /// <summary>Código CNAE de la actividad — eje E1 de la capa sectorial (Project-Hydra-Negocio/MATRIZ_SECTORIAL_PRL.md § 9.1).</summary>
    public string? Cnae { get; private set; }

    /// <summary>Convenio colectivo aplicado — eje E2 de la capa sectorial. Lo declara el cliente, nunca se deduce.</summary>
    public string? ConvenioAplicable { get; private set; }

    /// <summary>
    /// Si la actividad de la Empresa está en el Anexo I del RSP — determina si
    /// el supuesto b) del art. 32 bis.1 LPRL aplica al designar un recurso
    /// preventivo (F-40) y si el tope de F-13/F-05 por plantilla reducida es
    /// aplicable.
    /// </summary>
    public bool EsActividadAnexoI { get; private set; }

    /// <summary>
    /// F3 (verificación del modelo real, `f3-diseno-fisico-empresa-unificada…`
    /// §3) — <c>true</c> para las filas que ya eran Empresa antes de la
    /// unificación, <c>false</c> para las filas incorporadas desde
    /// Cliente/Subcontrata. NOT NULL: no hay "no aplica" para esta columna,
    /// a diferencia de las cuatro de abajo.
    /// </summary>
    public bool EsPropia { get; private set; } = true;

    /// <summary>
    /// Deuda transitoria de F3 (§2 del diseño físico) — antiguo
    /// <c>Cliente.EjecutivoUsuarioId</c>. NULL = "no aplica" (no es una fila
    /// ex-Cliente). Se retira cuando F4 redefina "gestor principal" con
    /// carteras múltiples por relación — no antes.
    /// </summary>
    public Guid? EjecutivoUsuarioId { get; private set; }

    /// <summary>
    /// Deuda transitoria de F3 — antiguo <c>Cliente.EsCritico</c>. NULL =
    /// "no aplica". Destino final: <c>RelacionEmpresarial</c> (F4).
    /// </summary>
    public bool? EsCritico { get; private set; }

    /// <summary>
    /// Deuda transitoria de F3 — antiguo <c>Cliente.Notas</c>. NULL =
    /// "no aplica" o sin nota. Destino final: <c>RelacionEmpresarial</c> (F4).
    /// Es la «Nota interna» de las fichas 360: la misma columna para la
    /// Empresa en su papel de Cliente y en su papel de Subcontrata
    /// (<see cref="FijarNotaInterna"/>), así que una Empresa con los dos
    /// papeles tiene una sola nota. No decide ningún rol: el discriminador de
    /// Cliente es <see cref="EsCritico"/>, no esta columna.
    /// </summary>
    public string? Notas { get; private set; }

    /// <summary>
    /// Deuda transitoria de F3 — antiguo <c>Subcontrata.NivelServicio</c>.
    /// Texto y no el enum <c>NivelServicioSubcontrata</c> a propósito: evita
    /// acoplar <c>Domain.Empresas</c> a <c>Domain.Subcontratas</c> por una
    /// columna que F4 va a retirar. NULL = "no aplica" (no es una fila
    /// ex-Subcontrata).
    /// </summary>
    public string? NivelServicio { get; private set; }

    private Empresa()
    {
    }

    public Empresa(string razonSocial, string? cif = null, string? cnae = null, string? convenioAplicable = null, bool esActividadAnexoI = false)
    {
        EstablecerRazonSocial(razonSocial);
        EstablecerCif(cif);
        EstablecerCnae(cnae);
        EstablecerConvenioAplicable(convenioAplicable);
        EsActividadAnexoI = esActividadAnexoI;
        EsPropia = true;
    }

    /// <summary>
    /// F3b — alta de la contraparte antes llamada Cliente. <c>cif</c> es
    /// obligatorio aquí, a diferencia del constructor de arriba, donde es
    /// opcional; el formato admitido es el mismo en los dos (CIF de empresa,
    /// o DNI o NIE de autónomo). <c>EsCritico</c>/<c>Notas</c>/
    /// <c>EjecutivoUsuarioId</c> son deuda transitoria de F3 (§2 del diseño
    /// físico) — se retiran a <c>RelacionEmpresarial</c> en F4, no antes.
    /// </summary>
    public static Empresa CrearComoCliente(string razonSocial, string cif, bool esCritico, string? notas, Guid? ejecutivoUsuarioId)
    {
        var empresa = new Empresa(razonSocial, cif) { EsPropia = false, EsCritico = esCritico, Notas = notas, EjecutivoUsuarioId = ejecutivoUsuarioId };
        return empresa;
    }

    /// <summary>
    /// Alta de una Empresa contraparte sin rol CAE en la propia fila (ADR-011 § 2.3): no es Empresa propia del Tenant
    /// (<see cref="EsPropia"/> = <c>false</c>, no cuenta para D-P11) y deja nulos los dos discriminadores de deuda F3
    /// (<see cref="EsCritico"/> y <see cref="NivelServicio"/>), así que no aparece como Cliente empresarial ni como
    /// Subcontrata de Outbound. El papel lo da la relación que la nombra; hoy, la de Empresa contratista de un contrato de
    /// acceso de Inbound (B-06). La identificación fiscal es obligatoria, con el mismo formato que el resto de altas.
    /// </summary>
    public static Empresa CrearComoContraparte(string razonSocial, string cif, string? cnae = null)
    {
        if (string.IsNullOrWhiteSpace(cif))
            throw new ArgumentException("La identificación fiscal es obligatoria.", nameof(cif));

        return new Empresa(razonSocial, cif, cnae) { EsPropia = false };
    }

    /// <summary>Completa los datos que faltan al dar de alta la contraparte o al incorporarla como Cliente empresarial.</summary>
    public void CompletarAltaContraparte(string? cnae, string? organizacionSpa)
    {
        if (EsPropia)
            throw new InvalidOperationException("La Empresa propia no puede darse de alta como contraparte.");
        if (DatosAltaContraparte.ErrorDeAlta(cnae, organizacionSpa) is { } motivo)
            throw new ArgumentException(motivo);

        if (Cnae is null) EstablecerCnae(cnae);
        if (OrganizacionSpa is not null) return;

        var nombre = organizacionSpa!.Trim();
        OrganizacionSpa = nombre.Equals(DatosAltaContraparte.SinSpa, StringComparison.OrdinalIgnoreCase)
            ? DatosAltaContraparte.SinSpa : nombre;
    }

    public void Actualizar(string razonSocial, string? cif, string? cnae = null, string? convenioAplicable = null, bool esActividadAnexoI = false)
    {
        EstablecerRazonSocial(razonSocial);
        EstablecerCif(cif);
        EstablecerCnae(cnae);
        EstablecerConvenioAplicable(convenioAplicable);
        EsActividadAnexoI = esActividadAnexoI;
    }

    /// <summary>F3b — reemplaza a <c>Cliente.Actualizar</c>: mismos cuatro campos, ahora sobre Empresa.</summary>
    public void ActualizarComoCliente(string razonSocial, string cif, bool esCritico, string? notas)
    {
        // Se valida todo antes de mutar: la importación omite la fila que lanza y guarda las demás, con esta Empresa ya cargada.
        var razonSocialNormalizada = NormalizarRazonSocial(razonSocial);
        var cifNormalizado = NormalizarCif(cif);

        RazonSocial = razonSocialNormalizada;
        Cif = cifNormalizado;
        EsCritico = esCritico;
        Notas = notas;
    }

    /// <summary>F3b — reemplaza a <c>Cliente.AsignarEjecutivo</c>.</summary>
    public void AsignarEjecutivo(Guid? ejecutivoUsuarioId) => EjecutivoUsuarioId = ejecutivoUsuarioId;

    /// <summary>
    /// F3b-Subcontrata — alta de la contraparte antes llamada Subcontrata. A
    /// diferencia de <see cref="CrearComoCliente"/>, el dominio admite CIF nulo
    /// (mismo criterio que tenía <c>Subcontrata.EstablecerCif</c>); la
    /// obligatoriedad la imponen los Commands de alta y edición de Subcontrata.
    /// <paramref name="nivelServicio"/> se recibe ya como texto (no como el
    /// enum <c>NivelServicioSubcontrata</c>) por el mismo motivo que
    /// <see cref="NivelServicio"/> es <c>string?</c>: evitar acoplar
    /// <c>Domain.Empresas</c> a <c>Domain.Subcontratas</c> por una columna
    /// que F4 va a retirar — la conversión enum→texto vive en el llamador
    /// (Application), que ya depende de <c>Domain.Subcontratas</c>.
    /// </summary>
    public static Empresa CrearComoSubcontrata(string razonSocial, string? cif, string nivelServicio)
    {
        var empresa = new Empresa(razonSocial, cif) { EsPropia = false, NivelServicio = nivelServicio };
        return empresa;
    }

    /// <summary>F3b-Subcontrata — reemplaza a <c>Subcontrata.Actualizar</c>: mismos dos campos, ahora sobre Empresa.</summary>
    public void ActualizarComoSubcontrata(string razonSocial, string? cif)
    {
        EstablecerRazonSocial(razonSocial);
        EstablecerCif(cif);
    }

    /// <summary>F3b-Subcontrata — reemplaza a <c>Subcontrata.CambiarNivelServicio</c>.</summary>
    public void CambiarNivelServicioComoSubcontrata(string nivelServicio) => NivelServicio = nivelServicio;

    /// <summary>
    /// Fija solo la nota interna (<see cref="Notas"/>), sin tocar la identidad
    /// ni los discriminadores de rol: quien edita la nota desde una ficha 360
    /// no reenvía razón social, CIF ni relaciones. Vacía o solo espacios
    /// equivale a no tener nota (<c>null</c>).
    /// </summary>
    public void FijarNotaInterna(string? notas)
    {
        var normalizada = string.IsNullOrWhiteSpace(notas) ? null : notas.Trim();

        if (normalizada is { Length: > LongitudMaximaNotas })
            throw new ArgumentException($"La nota interna no puede superar {LongitudMaximaNotas} caracteres.", nameof(notas));

        Notas = normalizada;
    }

    public void ActualizarFicha(
        string? canalFirmaDocumentos,
        bool? selloCustodiadoPorOperadorCae,
        string? firmanteDocumentos,
        string? modalidadOrganizacionPreventiva,
        string? organizacionSpa,
        string? contactoSpaNombre,
        string? contactoSpaTelefono,
        string? contactoSpaCorreo,
        string? mutua,
        string? contactoFormacionNombre,
        string? contactoFormacionTelefono,
        string? contactoFormacionCorreo,
        string? tecnicoPrlNombre,
        string? tecnicoPrlTelefono,
        string? tecnicoPrlCorreo)
    {
        var canalFirmaDocumentosNormalizado = NormalizarCampoFicha(canalFirmaDocumentos, LongitudMaximaCampoFicha);
        var firmanteDocumentosNormalizado = NormalizarCampoFicha(firmanteDocumentos, LongitudMaximaCampoFicha);
        var modalidadOrganizacionPreventivaNormalizado = NormalizarCampoFicha(modalidadOrganizacionPreventiva, LongitudMaximaCampoFicha);
        var organizacionSpaNormalizado = NormalizarCampoFicha(organizacionSpa, LongitudMaximaCampoFicha);
        var contactoSpaNombreNormalizado = NormalizarCampoFicha(contactoSpaNombre, LongitudMaximaCampoFicha);
        var contactoSpaTelefonoNormalizado = NormalizarCampoFicha(contactoSpaTelefono, LongitudMaximaTelefonoFicha);
        var contactoSpaCorreoNormalizado = NormalizarCampoFicha(contactoSpaCorreo, LongitudMaximaCorreoFicha);
        var mutuaNormalizado = NormalizarCampoFicha(mutua, LongitudMaximaCampoFicha);
        var contactoFormacionNombreNormalizado = NormalizarCampoFicha(contactoFormacionNombre, LongitudMaximaCampoFicha);
        var contactoFormacionTelefonoNormalizado = NormalizarCampoFicha(contactoFormacionTelefono, LongitudMaximaTelefonoFicha);
        var contactoFormacionCorreoNormalizado = NormalizarCampoFicha(contactoFormacionCorreo, LongitudMaximaCorreoFicha);
        var tecnicoPrlNombreNormalizado = NormalizarCampoFicha(tecnicoPrlNombre, LongitudMaximaCampoFicha);
        var tecnicoPrlTelefonoNormalizado = NormalizarCampoFicha(tecnicoPrlTelefono, LongitudMaximaTelefonoFicha);
        var tecnicoPrlCorreoNormalizado = NormalizarCampoFicha(tecnicoPrlCorreo, LongitudMaximaCorreoFicha);
        if (canalFirmaDocumentosNormalizado is not (null or CanalFirmaDocuSign or CanalFirmaPorCorreo))
            throw new ArgumentException("El canal de firma debe ser DocuSign o Por correo.", nameof(canalFirmaDocumentos));
        CanalFirmaDocumentos = canalFirmaDocumentosNormalizado;
        SelloCustodiadoPorOperadorCae = selloCustodiadoPorOperadorCae;
        FirmanteDocumentos = firmanteDocumentosNormalizado;
        ModalidadOrganizacionPreventiva = modalidadOrganizacionPreventivaNormalizado;
        OrganizacionSpa = organizacionSpaNormalizado;
        ContactoSpaNombre = contactoSpaNombreNormalizado;
        ContactoSpaTelefono = contactoSpaTelefonoNormalizado;
        ContactoSpaCorreo = contactoSpaCorreoNormalizado;
        Mutua = mutuaNormalizado;
        ContactoFormacionNombre = contactoFormacionNombreNormalizado;
        ContactoFormacionTelefono = contactoFormacionTelefonoNormalizado;
        ContactoFormacionCorreo = contactoFormacionCorreoNormalizado;
        TecnicoPrlNombre = tecnicoPrlNombreNormalizado;
        TecnicoPrlTelefono = tecnicoPrlTelefonoNormalizado;
        TecnicoPrlCorreo = tecnicoPrlCorreoNormalizado;
    }

    private static string? NormalizarCampoFicha(string? valor, int limite)
    {
        var normalizado = string.IsNullOrWhiteSpace(valor) ? null : valor.Trim();
        if (normalizado is not null && normalizado.Length > limite)
            throw new ArgumentException($"El campo no puede superar {limite} caracteres.", nameof(valor));
        return normalizado;
    }

    private void EstablecerRazonSocial(string razonSocial) => RazonSocial = NormalizarRazonSocial(razonSocial);

    private static string NormalizarRazonSocial(string razonSocial)
    {
        if (string.IsNullOrWhiteSpace(razonSocial))
            throw new ArgumentException("La razón social es obligatoria.", nameof(razonSocial));

        var normalizada = razonSocial.Trim();

        if (normalizada.Length > LongitudMaximaRazonSocial)
            throw new ArgumentException(
                $"La razón social no puede superar {LongitudMaximaRazonSocial} caracteres.", nameof(razonSocial));

        return normalizada;
    }

    private void EstablecerCif(string? cif) => Cif = NormalizarCif(cif);

    private static string? NormalizarCif(string? cif)
    {
        if (string.IsNullOrWhiteSpace(cif)) return null;

        var normalizado = cif.Trim().ToUpperInvariant();

        if (!ValidadorIdentificacion.EsIdentificacionFiscalValida(normalizado))
            throw new ArgumentException(MensajeIdentificacionFiscalInvalida, nameof(cif));

        return normalizado;
    }

    private void EstablecerCnae(string? cnae)
    {
        if (string.IsNullOrWhiteSpace(cnae))
        {
            Cnae = null;
            return;
        }

        var normalizado = cnae.Trim();
        if (normalizado.Length > LongitudMaximaCnae)
            throw new ArgumentException($"El CNAE no puede superar {LongitudMaximaCnae} caracteres.", nameof(cnae));

        Cnae = normalizado;
    }

    private void EstablecerConvenioAplicable(string? convenioAplicable)
    {
        if (string.IsNullOrWhiteSpace(convenioAplicable))
        {
            ConvenioAplicable = null;
            return;
        }

        var normalizado = convenioAplicable.Trim();
        if (normalizado.Length > LongitudMaximaConvenioAplicable)
            throw new ArgumentException(
                $"El convenio aplicable no puede superar {LongitudMaximaConvenioAplicable} caracteres.", nameof(convenioAplicable));

        ConvenioAplicable = normalizado;
    }
}
