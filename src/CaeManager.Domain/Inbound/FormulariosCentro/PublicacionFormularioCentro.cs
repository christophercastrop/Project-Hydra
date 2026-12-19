using System.Globalization;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Plantillas;

namespace CaeManager.Domain.Inbound.FormulariosCentro;

/// <summary>B-30. Una edición por requisito del Centro e idioma. Una nueva publicación no altera la anterior.</summary>
public sealed class PublicacionFormularioCentro : EntidadConTenant
{
    public Guid CentroId { get; private set; }
    public Guid RequisitoId { get; private set; }
    public Guid PlantillaDocumentoVersionId { get; private set; }
    public string Idioma { get; private set; } = string.Empty;
    public string HuellaSha256 { get; private set; } = string.Empty;
    private Guid[] _camposAbiertos = [];
    private Guid[] _columnas = [];
    public Guid[] CamposAbiertos { get => _camposAbiertos.ToArray(); private set => _camposAbiertos = value; }
    public Guid[] Columnas { get => _columnas.ToArray(); private set => _columnas = value; }
    public int? FilasPorPagina { get; private set; }
    public double? Paso { get; private set; }
    public Guid PublicadaPorUsuarioId { get; private set; }
    public DateTime PublicadaEnUtc { get; private set; }
    public Guid? RetiradaPorUsuarioId { get; private set; }
    public DateTime? RetiradaEnUtc { get; private set; }

    private PublicacionFormularioCentro() { }

    public static PublicacionFormularioCentro Publicar(PlantillaRequisitos requisitos, Guid requisitoId,
        TipoDocumento tipo, PlantillaDocumento plantilla, PlantillaDocumentoVersion version, string idioma,
        IReadOnlyCollection<Guid> abiertos, IReadOnlyCollection<Guid> columnas, int? filasPorPagina, double? paso,
        Guid usuarioId, DateTime ahoraUtc)
    {
        if (usuarioId == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < version.ConfirmadaEnUtc)
            throw new ArgumentException("La publicación necesita un usuario y un instante UTC posterior a la confirmación.");
        if (!Correspondencia(requisitos, requisitoId, tipo, plantilla, version))
            throw new InvalidOperationException("La versión no corresponde al requisito activo de este Centro.");
        if (!CamposValidos(version, plantilla, tipo, abiertos, columnas, filasPorPagina, paso))
            throw new InvalidOperationException("La configuración incluye campos ajenos o no admitidos.");

        return new()
        {
            CentroId = requisitos.CentroId!.Value,
            RequisitoId = requisitoId,
            PlantillaDocumentoVersionId = version.Id,
            Idioma = NormalizarIdioma(idioma),
            HuellaSha256 = version.HashSha256ArchivoOriginal!.ToLowerInvariant(),
            CamposAbiertos = abiertos.Order().ToArray(),
            Columnas = columnas.Order().ToArray(),
            FilasPorPagina = filasPorPagina,
            Paso = paso,
            PublicadaPorUsuarioId = usuarioId,
            PublicadaEnUtc = ahoraUtc,
        };
    }

    public static string NormalizarIdioma(string idioma)
    {
        if (string.IsNullOrWhiteSpace(idioma) || idioma.Length > 16 || idioma.Any(c => !char.IsAsciiLetter(c) && c != '-')
            || idioma.Split('-').Any(s => s.Length is < 2 or > 8))
            throw new ArgumentException("Idioma del formulario no válido.", nameof(idioma));
        var cultura = CultureInfo.GetCultureInfo(idioma);
        if (cultura.TwoLetterISOLanguageName.Length is not (2 or 3) || cultura.Name.Length == 0
            || !string.Equals(cultura.Name, idioma, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Idioma del formulario no reconocido.", nameof(idioma));
        return cultura.Name.ToLowerInvariant();
    }

    public void Retirar(Guid usuarioId, DateTime ahoraUtc)
    {
        if (RetiradaEnUtc.HasValue)
            throw new InvalidOperationException("La publicación ya se ha retirado.");
        if (usuarioId == Guid.Empty || ahoraUtc.Kind != DateTimeKind.Utc || ahoraUtc < PublicadaEnUtc)
            throw new ArgumentException("La retirada necesita un usuario y una fecha UTC válida.");
        RetiradaPorUsuarioId = usuarioId;
        RetiradaEnUtc = ahoraUtc;
    }

    public bool SigueVigente(PlantillaRequisitos requisitos, TipoDocumento tipo, PlantillaDocumento plantilla,
        PlantillaDocumentoVersion version) =>
        RetiradaEnUtc is null && TenantId == requisitos.TenantId && CentroId == requisitos.CentroId
        && PlantillaDocumentoVersionId == version.Id && Correspondencia(requisitos, RequisitoId, tipo, plantilla, version)
        && string.Equals(HuellaSha256, version.HashSha256ArchivoOriginal, StringComparison.OrdinalIgnoreCase)
        && CamposValidos(version, plantilla, tipo, _camposAbiertos, _columnas, FilasPorPagina, Paso);

    private static bool CamposValidos(PlantillaDocumentoVersion version, PlantillaDocumento plantilla, TipoDocumento tipo,
        IReadOnlyCollection<Guid> abiertos, IReadOnlyCollection<Guid> columnas, int? filasPorPagina, double? paso)
    {
        var campos = version.Elementos;
        var ids = campos.Select(c => c.Id).ToHashSet();
        if (campos.Count == 0 || ids.Count != campos.Count || ids.Contains(Guid.Empty)
            || abiertos.Distinct().Count() != abiertos.Count || columnas.Distinct().Count() != columnas.Count
            || !ids.IsSupersetOf(abiertos) || !ids.IsSupersetOf(columnas))
            return false;
        foreach (var c in campos)
        {
            if (c.PlantillaDocumentoVersionId != version.Id || c.TenantId != version.TenantId
                || !double.IsFinite(c.X + c.Y + c.Alto + c.Ancho) || c.X < 0 || c.Y < 0 || c.Alto <= 0 || c.Ancho <= 0
                || c.Tipo == TipoElementoPlantilla.Imagen || !Enum.IsDefined(c.Tipo))
                return false;
            var admitida = c.FuenteDato switch
            {
                null => c.Tipo == TipoElementoPlantilla.Firma && !abiertos.Contains(c.Id),
                _ when c.Tipo == TipoElementoPlantilla.Firma => false,
                FuenteDatoPlantilla.Manual => abiertos.Contains(c.Id),
                FuenteDatoPlantilla.TrabajadorNombreCompleto or FuenteDatoPlantilla.TrabajadorDni or FuenteDatoPlantilla.TrabajadorPuesto =>
                    tipo.AmbitoAplicacion == AmbitoAplicacion.Trabajador && (columnas.Count == 0 || columnas.Contains(c.Id)),
                FuenteDatoPlantilla.EmpresaRazonSocial or FuenteDatoPlantilla.EmpresaCif or FuenteDatoPlantilla.ClienteRazonSocial
                    or FuenteDatoPlantilla.CentroNombre or FuenteDatoPlantilla.CentroDireccion or FuenteDatoPlantilla.DocumentoFechaGeneracion
                    or FuenteDatoPlantilla.EmpresaResponsablePrl or FuenteDatoPlantilla.EmpresaRepresentanteLegal or FuenteDatoPlantilla.Constante => true,
                _ => false,
            };
            if (!admitida)
                return false;
        }
        var tabla = campos.Where(c => columnas.Contains(c.Id)).ToList();
        return tabla.Count == 0 ? !filasPorPagina.HasValue && !paso.HasValue
            : plantilla.FormatoOrigen == FormatoOrigenPlantilla.PdfVisual && tipo.AmbitoAplicacion == AmbitoAplicacion.Trabajador
                && filasPorPagina is >= 1 and <= 200 && paso is { } altura && double.IsFinite(altura) && altura > 0
                && tabla.All(c => c.Pagina == tabla[0].Pagina && c.Alto <= altura)
                && tabla.Max(c => c.Y + c.Alto) <= tabla.Min(c => c.Y) + altura
                && tabla.Any(c => c.FuenteDato is FuenteDatoPlantilla.TrabajadorNombreCompleto or FuenteDatoPlantilla.TrabajadorDni);
    }

    private static bool Correspondencia(PlantillaRequisitos requisitos, Guid requisitoId, TipoDocumento tipo,
        PlantillaDocumento plantilla, PlantillaDocumentoVersion version) =>
        requisitos.Activa && !requisitos.EstaEliminado && requisitos.CentroId is { } centro && plantilla.CentroId == centro
        && tipo.TenantId == requisitos.TenantId && plantilla.TenantId == requisitos.TenantId && version.TenantId == requisitos.TenantId
        && requisitos.Requisitos.Any(r => r.Id == requisitoId && r.TenantId == requisitos.TenantId && r.Activo
            && r.AmbitoDocumento == AmbitoDocumentoRequisito.EspecificoCentro && r.TipoDocumentoId == tipo.Id
            && r.Entidad is EntidadRequisito.Empresa or EntidadRequisito.Trabajador)
        && !tipo.Archivado && !tipo.RevelaSalud && plantilla.TipoDocumentoId == tipo.Id && plantilla.AmbitoAplicacion == tipo.AmbitoAplicacion
        && plantilla.Origen == OrigenPlantilla.Externa && plantilla.Estado == EstadoPlantillaDocumento.Activa
        && plantilla.FormatoOrigen is FormatoOrigenPlantilla.PdfVisual or FormatoOrigenPlantilla.PdfConCampos
        && plantilla.VersionActualId == version.Id && version.PlantillaDocumentoId == plantilla.Id
        && version.EstadoConfiguracion == EstadoConfiguracionPlantilla.Confirmada && version.ConfirmadaEnUtc.HasValue
        && !string.IsNullOrWhiteSpace(version.ArchivoOriginalUrl)
        && version.HashSha256ArchivoOriginal is { Length: 64 } huella && huella.All(char.IsAsciiHexDigit);
}
