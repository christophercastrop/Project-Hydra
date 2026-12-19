using System.Globalization;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;

/// <summary>D-30. La traza acredita la generación de la copia, sin conservar su contenido.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record PrepararImpresionAptosHoyQuery(Guid CentroId) : IRequest<ImpresionAptosHoyDto?>;

public sealed record ImpresionAptosHoyDto(string Centro, DateTime ConsultaUtc, DateOnly Dia,
    IReadOnlyList<FilaImpresionAptosHoyDto> Personas);

public sealed record FilaImpresionAptosHoyDto(string Nombre, string DocumentoParcial, string? EmpresaContratista, bool Apto);

public sealed class PrepararImpresionAptosHoyQueryHandler(
    IAutorizacionInbound autorizacion, IAlcanceDatosService alcance, ICentrosQueryContext centros,
    IEmpresasQueryContext empresas, ISender mediador, IContratosAccesoQueryContext contratos,
    IInvalidadorAlcance invalidador, ICurrentUserService usuario, IActorAuditoria actor,
    ITenantActual tenant, IRegistroExportacionService registro, TimeProvider reloj)
    : IRequestHandler<PrepararImpresionAptosHoyQuery, ImpresionAptosHoyDto?>
{
    public async Task<ImpresionAptosHoyDto?> Handle(PrepararImpresionAptosHoyQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty)
            return null;
        var identidad = await actor.ObtenerAsync();
        if (identidad.ResolverTipoActor() != TipoActor.Persona || identidad.ActorRealUsuarioId != id
            || identidad.UsuarioSimuladoId.HasValue || identidad.Via is TipoViaAcceso.SesionPrivilegiada or TipoViaAcceso.Desconocida)
            return null;

        var instante = reloj.GetUtcNow().UtcDateTime;
        var dia = DiaDeNegocio.De(instante);
        async Task<bool> SigueVigenteAsync() => !contratos.HayTransaccionAbierta && tenant.TenantId == propietario
            && await usuario.ObtenerUsuarioActualIdAsync() == id && await actor.ObtenerAsync() == identidad
            && DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime) == dia;

        Task<ImpresionAptosHoyDto?> LeerAsync() => contratos.EnInstantaneaDeLecturaAsync<ImpresionAptosHoyDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, dentro)
                || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, dentro)
                || !await alcance.CentroVisibleAsync(request.CentroId, dentro))
                return null;
            var centro = await centros.Centros.Where(c => c.Id == request.CentroId && !c.EstaEliminado)
                .Select(c => c.Nombre).SingleOrDefaultAsync(dentro);
            if (string.IsNullOrWhiteSpace(centro))
                return null;

            // Incluso para el Gestor CAE la identidad procede del contrato más reciente. El contrato
            // que motivó un bloqueo o una tolerancia podría revelar información en una copia impresa.
            var filas = await mediador.Send(new ObtenerAptosHoyDelCentroQuery(request.CentroId)
            {
                DiaImpresion = dia
            }, dentro);
            if (filas.Count == 0 || filas.Any(f => f.ProyeccionCompleta
                || f.Estado is not (EstadoAptitudInbound.Apto or EstadoAptitudInbound.NoApto)))
                return null;
            var ids = filas.Select(f => f.EmpresaContratistaId).Distinct().ToList();
            var visibles = await EmpresasContratistasInbound.ParaPresentacionAsync(empresas.Empresas, alcance, usuario, dentro);
            var nombres = await visibles.Where(e => ids.Contains(e.Id))
                .Select(e => new { e.Id, e.RazonSocial }).ToDictionaryAsync(e => e.Id, e => e.RazonSocial, dentro);
            var personas = filas.Select(f => new FilaImpresionAptosHoyDto(f.Nombre,
                    DniParcialAptosHoy.Enmascarar(f.DocumentoIdentidad), nombres.GetValueOrDefault(f.EmpresaContratistaId),
                    f.Estado == EstadoAptitudInbound.Apto))
                .OrderBy(f => f.Nombre, StringComparer.InvariantCultureIgnoreCase)
                .ThenBy(f => f.EmpresaContratista, StringComparer.InvariantCultureIgnoreCase)
                .ThenBy(f => f.DocumentoParcial, StringComparer.Ordinal).ToArray();
            return new(centro, instante, dia, personas);
        }, ct);

        var copia = await LeerAsync();
        if (copia is null || !await SigueVigenteAsync())
            return null;
        await registro.RegistrarAsync(nameof(ContratoAcceso), copia.Personas.Count, new Dictionary<string, string>
        {
            ["finalidad"] = "impresion-aptos-hoy",
            ["centroId"] = request.CentroId.ToString("D"),
            ["consultaUtc"] = instante.ToString("O", CultureInfo.InvariantCulture)
        }, ct);
        if (!await SigueVigenteAsync())
            return null;
        var actual = await LeerAsync();
        return actual?.Centro == copia.Centro && actual.Personas.SequenceEqual(copia.Personas) && await SigueVigenteAsync()
            ? copia : null;
    }
}
