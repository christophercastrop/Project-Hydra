using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Plantillas.Commands.IniciarLoteGeneracionDocumentos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.FormulariosCentro;

[AreaDelEncargo("AutorizacionesLectura")]
public sealed record DescargarFormularioCentroTecQuery(Guid ContratoAccesoId, Guid PublicacionId, string Idioma,
    IReadOnlyList<Guid> Trabajadores, IReadOnlyList<EdicionCasillaTec> Ediciones) : IRequest<DescargaFormularioCentroTec?>
{
    public override string ToString() => nameof(DescargarFormularioCentroTecQuery);
}

public sealed record EdicionCasillaTec(Guid CampoId, Guid? TrabajadorId, string Valor)
{
    public override string ToString() => nameof(EdicionCasillaTec);
}

public sealed record CasillaPendienteTec(Guid CampoId, Guid? TrabajadorId);
public sealed record PdfFormularioCentroTec(byte[] Pdf, IReadOnlyList<Guid> Trabajadores,
    IReadOnlyList<CasillaPendienteTec> ObligatoriosVacios, IReadOnlyList<Guid> ValoresNoReconocidos)
{
    public override string ToString() => nameof(PdfFormularioCentroTec);
}

/// <summary>El consumidor conserva la reserva hasta terminar de enviar los PDF y después desecha la descarga.</summary>
public sealed class DescargaFormularioCentroTec : IDisposable
{
    private readonly ReservaMemoriaDocumentos _reserva;
    internal DescargaFormularioCentroTec(EdicionFormularioCentroTec edicion, IReadOnlyList<PdfFormularioCentroTec> copias,
        ReservaMemoriaDocumentos reserva, Guid centroId, Guid empresaId, IReadOnlyDictionary<Guid, Guid> asignaciones)
    {
        Edicion = edicion;
        CentroId = centroId;
        EmpresaId = empresaId;
        Asignaciones = asignaciones;
        PublicacionId = edicion.PublicacionId;
        VersionId = edicion.VersionId;
        NumeroVersion = edicion.NumeroVersion;
        Idioma = edicion.Idioma;
        Copias = copias;
        _reserva = reserva;
    }

    public Guid PublicacionId { get; }
    internal EdicionFormularioCentroTec Edicion { get; }
    internal Guid CentroId { get; }
    internal Guid EmpresaId { get; }
    internal IReadOnlyDictionary<Guid, Guid> Asignaciones { get; }
    public IReadOnlyList<Guid> Generaciones { get; internal set; } = [];
    public Guid VersionId { get; }
    public int NumeroVersion { get; }
    public string Idioma { get; }
    public IReadOnlyList<PdfFormularioCentroTec> Copias { get; }

    public void Dispose()
    {
        foreach (var copia in Copias)
            CryptographicOperations.ZeroMemory(copia.Pdf);
        _reserva.Dispose();
    }
}

public sealed class DescargarFormularioCentroTecQueryHandler(IAutorizacionInbound autorizacion, ITenantActual tenant,
    ICurrentUserService usuario, ISender mediador,
    ILectorArchivoFormularioCentroTec archivos, IEmpresasQueryContext empresas, ITrabajadoresQueryContext trabajadores,
    INombresDeEmpresaPropia contactos, IPresupuestoMemoriaDocumentos presupuesto, ICompositorFormularioCentroPdf compositor)
    : IRequestHandler<DescargarFormularioCentroTecQuery, DescargaFormularioCentroTec?>
{
    public async Task<DescargaFormularioCentroTec?> Handle(DescargarFormularioCentroTecQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            || !await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario)
            || tenant.TenantId is not { } tec || tec == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || request.ContratoAccesoId == Guid.Empty || request.PublicacionId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.Idioma) || request.Idioma.Length > 16
            || request.Trabajadores is null || request.Ediciones is null
            || request.Trabajadores.Count > IniciarLoteGeneracionDocumentosCommandValidator.MaximoTrabajadoresPorLote)
            return null;

        var ids = request.Trabajadores.ToArray();
        if (ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            return null;

        async Task<bool> AutorizadoAsync() => tenant.TenantId == tec && await usuario.ObtenerUsuarioActualIdAsync() == actor
            && await autorizacion.TieneAsync(CapacidadInbound.ParticipanteTec, ct)
            && await AutorizacionLecturaAutoridad.EsAdministradorAsync(usuario);

        var inicial = await archivos.EnLecturaIndependienteAsync(token => ResolverAsync(request, tec, ids, token), ct);
        if (inicial is null || !await AutorizadoAsync())
            return null;

        var editables = new CasillasEditables(inicial.Plantilla, ids);
        if (request.Ediciones.Count > editables.Maximo)
            return null;
        var cambios = ImmutableDictionary.CreateBuilder<CasillaFormularioTec, string>();
        foreach (var casilla in request.Ediciones)
        {
            if (casilla is null)
                return null;
            var clave = new CasillaFormularioTec(casilla.CampoId, casilla.TrabajadorId);
            if (!editables.Admite(clave, casilla.Valor) || !cambios.TryAdd(clave, casilla.Valor))
                return null;
        }

        var copias = new List<PdfFormularioCentroTec>();
        ReservaMemoriaDocumentos? reserva = null;
        byte[]? original = null;
        var componiendo = false;
        try
        {
            var edicion = inicial.Archivo.Edicion;
            var plantilla = inicial.Plantilla;
            await using (var flujo = await inicial.Archivo.AbrirAsync(ct))
            {
                if (!flujo.CanSeek || flujo.Length is <= 0 or > LimitesArchivoSubido.TamanoMaximoBytes)
                    return null;
                if (!presupuesto.TryReservar(4L * LimitesArchivoSubido.TamanoMaximoBytes, out reserva))
                    throw new PresupuestoMemoriaAgotadoException();
                original = new byte[checked((int)flujo.Length)];
                flujo.Position = 0;
                await flujo.ReadExactlyAsync(original, ct);
            }

            var motor = new PreparadorFormularioCentroTec(compositor);
            long retenido = 0;
            componiendo = true;
            await foreach (var copia in motor.GenerarAsync(plantilla, original, inicial.Datos, ids, cambios.ToImmutable(), ct))
            {
                var pdf = copia.Relleno.Pdf;
                copias.Add(new(pdf, copia.Trabajadores, copia.ObligatoriosVacios.Select(c =>
                    new CasillaPendienteTec(c.CampoId, c.TrabajadorId)).ToArray(),
                    copia.Relleno.ValoresNoReconocidos.Select(a => a.ElementoId).ToArray()));
                if (pdf.Length is 0 or > LimitesArchivoSubido.TamanoMaximoBytes)
                    return null;
                retenido += pdf.LongLength;
                if (!reserva.TryAmpliarA(retenido + 4L * LimitesArchivoSubido.TamanoMaximoBytes))
                    throw new PresupuestoMemoriaAgotadoException();
            }

            componiendo = false;
            if (copias.Count == 0 || !await AutorizadoAsync())
                return null;
            var final = await archivos.EnLecturaIndependienteAsync(token => ResolverAsync(request, tec, ids, token), ct);
            if (final is null || final.Archivo.Edicion != edicion || !await AutorizadoAsync()
                || inicial.CentroId != final.CentroId || ids.Any(id => inicial.Asignaciones[id] != final.Asignaciones[id])
                || inicial.Datos != (final.Datos with { Asignados = inicial.Datos.Asignados })
                || !inicial.Datos.Asignados.SequenceEqual(final.Datos.Asignados))
                return null;

            reserva.ReducirA(retenido);
            var descarga = new DescargaFormularioCentroTec(edicion, copias, reserva, final.CentroId,
                final.Datos.EmpresaId, final.Asignaciones);
            reserva = null;
            return descarga;
        }
        catch (EntradaPdfRetenidaException retenida)
        {
            // No consta que terminara el proceso que recibió el PDF: su reserva no se devuelve.
            foreach (var copia in copias)
                CryptographicOperations.ZeroMemory(copia.Pdf);
            retenida.RetenerHastaQueTermine(reserva);
            reserva = null;
            throw new PresupuestoMemoriaAgotadoException();
        }
        catch (InvalidOperationException) when (componiendo)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException
            or ArgumentException or ArchivoAlmacenadoDemasiadoGrandeException)
        {
            return null;
        }
        finally
        {
            if (original is not null)
                CryptographicOperations.ZeroMemory(original);
            if (reserva is not null)
            {
                foreach (var copia in copias)
                    CryptographicOperations.ZeroMemory(copia.Pdf);
                reserva.Dispose();
            }
        }
    }

    private sealed record Seleccion(ArchivoFormularioCentroTec Archivo, FormularioCentroTec Plantilla,
        Guid CentroId, IReadOnlyDictionary<Guid, Guid> Asignaciones, DatosFormularioTec Datos);

    private async Task<Seleccion?> ResolverAsync(DescargarFormularioCentroTecQuery request, Guid tec, Guid[] ids, CancellationToken ct)
    {
        var contrato = request.ContratoAccesoId;
        var sujeto = ids.Length == 0 ? SujetoRequerimientoTec.Empresa : SujetoRequerimientoTec.Trabajador;
        var filas = await mediador.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false) { ContratoDelPlanId = contrato }, ct);
        var aplicables = filas.Where(f => f.ContratoAccesoId == contrato && f.Sujeto == sujeto && !f.EsAptitudMedica
            && (ids.Length == 0 || f.AsignacionConfirmada && ids.Contains(f.SujetoId))).ToArray();
        if (aplicables.Length == 0 || tenant.TenantId != tec)
            return null;
        var archivo = await archivos.ResolverAsync(contrato, request.PublicacionId, request.Idioma, ct);
        if (archivo is null)
            return null;
        var edicion = archivo.Edicion;
        if (edicion.TenantPropietarioId == tec || edicion.TenantPropietarioId == Guid.Empty || edicion.ContratoAccesoId != contrato
            || edicion.Entidad != sujeto.ToString() || edicion.PublicacionId != request.PublicacionId || edicion.Idioma != request.Idioma)
            return null;
        var efectivos = aplicables.Where(f => f.TipoDocumentoId == edicion.TipoDocumentoId && f.Niveles.Any(n =>
            n.RequisitoId == edicion.RequisitoId && n.CapaPlantilla == "DeCentro" && n.AmbitoDocumento == "EspecificoCentro")).ToArray();
        if (efectivos.Length != Math.Max(1, ids.Length) || efectivos.Select(f => f.SujetoId).Distinct().Count() != efectivos.Length)
            return null;

        var propias = await empresas.Empresas.Where(e => e.TenantId == tec && e.EsPropia && !e.EstaEliminado)
            .Select(e => new { e.Id, e.RazonSocial, e.Cif }).Take(2).ToListAsync(ct);
        if (propias.Count != 1 || ids.Length == 0 && propias[0].Id != efectivos[0].SujetoId)
            return null;
        var propia = propias[0];
        FormularioCentroTec? plantilla;
        try
        {
            plantilla = ProyeccionFormularioCentro.Crear(edicion, tec, propia.Id);
        }
        catch (JsonException)
        {
            return null;
        }
        if (plantilla is null)
            return null;
        var fuentes = plantilla.Campos.Concat(plantilla.Tabla?.Columnas ?? []).Select(c => c.Fuente).ToHashSet();
        var conDocumento = fuentes.Contains(FuenteFormularioCentro.TrabajadorDocumento);
        var conPuesto = fuentes.Contains(FuenteFormularioCentro.TrabajadorPuesto);
        var hoy = DiaDeNegocio.Hoy();
        var personas = await trabajadores.Trabajadores.Where(t => t.TenantId == tec && ids.Contains(t.Id))
            .ConFormularioDelCentro(propia.Id, hoy)
            .OrderBy(t => t.Id).Select(t => new AsignadoFormularioTec(tec, contrato, propia.Id, t.Id,
                (t.Nombre + " " + t.Apellidos).Trim(), conDocumento ? t.Dni : null, conPuesto ? t.Puesto : null)).ToListAsync(ct);
        if (personas.Count != ids.Length)
            return null;

        var nombres = await contactos.ObtenerAsync(propia.Id, fuentes.Contains(FuenteFormularioCentro.RepresentanteLegal),
            fuentes.Contains(FuenteFormularioCentro.ResponsablePrl), ct);
        var centro = efectivos[0].CentroDelContratoId;
        if (centro == Guid.Empty || efectivos.Any(f => f.CentroDelContratoId != centro)
            || ids.Length > 0 && efectivos.Any(f => f.AsignacionId.GetValueOrDefault() == Guid.Empty))
            return null;
        var asignaciones = efectivos.Where(f => f.AsignacionId.HasValue).ToDictionary(f => f.SujetoId, f => f.AsignacionId!.Value);
        return new(archivo, plantilla, centro, asignaciones, new(tec, contrato, propia.Id, propia.RazonSocial, propia.Cif ?? string.Empty,
            efectivos[0].ClienteEmpresarialNombre, efectivos[0].CentroNombre, edicion.Direccion, null,
            edicion.FechaInicio, edicion.FechaFin, nombres.RepresentanteLegal, null, nombres.ResponsablePrl, null, personas));
    }
}
