using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class VinculoContratoPorCifBajoRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_releer_el_contrato_se_exige_reconfirmar_el_CIF_cambiado_sin_tocar_su_version(bool porAtajo)
    {
        const string cifAnterior = "B12345674";
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var usuario = new CurrentUserServiceFalso(_gestora, Roles.Administrador, _tce.Id);
        var actor = new ActorFijo(_gestora);
        // El atajo guarda con EF y necesita el interceptor. El vínculo directo escribe su propia auditoría.
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena))
            .AddInterceptors(new AuditoriaInterceptor(actor), new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        await using var pantalla = new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
        var repositorio = new ContratoAccesoRepository(pantalla);
        var seguido = (await repositorio.ObtenerConParticipacionesPorIdAsync(_contrato))!;
        var cartera = new CarteraMemoizada(seguido.ClienteEmpresarialId);
        var puerta = new PuertaQuePermite();
        var ficha = new ObtenerContratoAccesoPorIdQueryHandler(pantalla, cartera,
            PoliticaNotaInternaPruebas.Con(Roles.Administrador), puerta);
        var filas = new ObtenerDatosDeFilasContratoAccesoQueryHandler(pantalla, pantalla, pantalla, cartera, puerta, tenant, usuario);
        var referencias = new ObtenerContratosReferenciaVinculoQueryHandler(pantalla, cartera, puerta);

        Task<Result> VincularAsync(Guid version, string cifConfirmado) => porAtajo
            ? new VincularComoEnContratoCommandHandler(repositorio, pantalla, cartera, pantalla, puerta,
                new TenantTecDeReferenciaElegibleEnBase(pantalla), new BloqueoEmpresaContratistaDelAtajoEnBase(pantalla), cartera)
                .Handle(new(_contrato, version, cifConfirmado), default)
            : new VincularTenantContratistaCommandHandler(repositorio, cartera, puerta,
                new VinculoContratoPorCifEnBase(pantalla, actor), cartera).Handle(new(_contrato, version, cifConfirmado), default);

        await using var edicion = ContextoRuntime(_tce.Id);
        // Antes de abrir la ficha, EF ya sigue una versión anterior. Sin relectura fallaría por versión.
        await EditarNotasAsync(edicion, seguido.Version);
        await CambiarCifAsync(edicion, seguido.EmpresaContratistaId, cifAnterior);
        var anterior = porAtajo ? await CrearReferenciaAsync(edicion, seguido, _otroTce.Id) : null;
        var inicial = (await ficha.Handle(new(_contrato), default))!;
        inicial.Version.Should().NotBe(seguido.Version);
        var empresaSeguida = await pantalla.Empresas.SingleAsync(e => e.Id == inicial.EmpresaContratistaId);
        var visto = (await filas.Handle(new([_contrato]), default)).Single().EmpresaCif;
        visto.Should().Be(cifAnterior);
        if (anterior is not null)
        {
            (await referencias.Handle(new(_contrato), default))!.Id.Should().Be(anterior.Id);
            anterior.Finalizar(DiaDeNegocio.Hoy().AddDays(-1));
            await edicion.SaveChangesAsync();
        }

        // La referencia anterior ya no bloquea la corrección. La nueva sí permitiría vincular de inmediato.
        await CambiarCifAsync(edicion, seguido.EmpresaContratistaId, CifTec);
        if (porAtajo)
        {
            var nueva = await CrearReferenciaAsync(edicion, seguido, _tec.Id);
            (await referencias.Handle(new(_contrato), default))!.Id.Should().Be(nueva.Id);
        }
        (await VersionAsync(_contrato)).Should().Be(inicial.Version);
        pantalla.Entry(seguido).State.Should().Be(EntityState.Unchanged);
        empresaSeguida.Cif.Should().Be(visto);

        (await VincularAsync(inicial.Version, visto!)).Error.Should().Be(VinculoTenantContratistaErrores.CifModificado);
        await ComprobarReversionAsync(_tce.Id, _contrato, inicial.Version);
        await using var lectura = Contexto(_tce.Id);
        var destino = lectura.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).Where(c => c.Id == _contrato);
        (await destino.SingleAsync()).Participaciones.Single().TenantContratistaId.Should().BeNull();

        var recargado = (await ficha.Handle(new(_contrato), default))!;
        recargado.Version.Should().Be(inicial.Version);
        recargado.Vinculado.Should().BeFalse();
        var confirmado = (await filas.Handle(new([_contrato]), default)).Single().EmpresaCif;
        confirmado.Should().Be(CifTec);
        (await VincularAsync(recargado.Version, confirmado!)).EsExitoso.Should().BeTrue();

        var contrato = await destino.SingleAsync();
        contrato.TenantContratistaId.Should().Be(_tec.Id);
        contrato.Participaciones.Single().TenantContratistaId.Should().Be(_tec.Id);
        contrato.Version.Should().NotBe(inicial.Version);
        if (porAtajo)
        {
            var auditoria = await lectura.RegistrosAuditoria.SingleAsync(r => r.EntidadId == _contrato);
            auditoria.EntidadTipo.Should().Be(nameof(ContratoAcceso));
            auditoria.Accion.Should().Be("Modificado");
            auditoria.UsuarioId.Should().Be(_gestora);
            (await lectura.ConsultasCifInbound.AnyAsync()).Should().BeFalse();
            await using var consultado = Contexto(_tec.Id);
            (await consultado.ConsultasCifInbound.AnyAsync()).Should().BeFalse();
        }
        else
        {
            await ComprobarVinculoUnicoAsync();
            var consulta = await lectura.ConsultasCifInbound.SingleAsync();
            consulta.Cif.Should().Be(confirmado);
            consulta.Encontrado.Should().BeTrue();
        }
    }

    [Fact]
    public async Task El_CIF_confirmado_sin_coincidencia_cuenta_una_consulta_sin_auditar_un_vinculo()
    {
        await using var pantalla = ContextoRuntime(_tce.Id);
        var repositorio = new ContratoAccesoRepository(pantalla);
        var contrato = (await repositorio.ObtenerPorIdAsync(_contratoSinTenant))!;
        var cartera = new CarteraMemoizada(contrato.ClienteEmpresarialId);
        var vincular = new VincularTenantContratistaCommandHandler(repositorio, cartera, new PuertaQuePermite(),
            new VinculoContratoPorCifEnBase(pantalla, new ActorFijo(_gestora)), cartera);

        (await vincular.Handle(new(contrato.Id, contrato.Version, CifSinTenant), default)).Error
            .Should().Be(VinculoTenantContratistaErrores.SinCoincidencia);
        await ComprobarReversionAsync(_tce.Id, contrato.Id, contrato.Version, trazasPrevias: 1);
        await using var lectura = Contexto(_tce.Id);
        var consulta = await lectura.ConsultasCifInbound.SingleAsync();
        consulta.Cif.Should().Be(CifSinTenant);
        consulta.UsuarioConsultanteId.Should().Be(_gestora);
        consulta.Encontrado.Should().BeFalse();
    }

    private static async Task CambiarCifAsync(CaeManagerDbContext edicion, Guid empresaId, string cif)
    {
        var cambio = await new UsoCifEmpresaContratistaEnBase(edicion).EjecutarConContratosBloqueadosAsync(empresaId, async (bloqueado, ct) =>
        {
            bloqueado.Should().BeFalse();
            var empresa = await edicion.Empresas.SingleAsync(e => e.Id == empresaId, ct);
            empresa.Actualizar(empresa.RazonSocial, cif, empresa.Cnae, empresa.ConvenioAplicable, empresa.EsActividadAnexoI);
            await edicion.SaveChangesAsync(ct);
            return Result.Exito();
        });
        cambio.EsExitoso.Should().BeTrue();
    }

    private static async Task<ContratoAcceso> CrearReferenciaAsync(CaeManagerDbContext edicion, ContratoAcceso destino, Guid tenantTec)
    {
        var referencia = ContratoAcceso.Crear(destino.ClienteEmpresarialId, destino.CentroId, destino.EmpresaContratistaId,
            DiaDeNegocio.Hoy().AddDays(-30), null, null);
        referencia.VincularTenantContratista(tenantTec);
        edicion.ContratosAcceso.Add(referencia);
        await edicion.SaveChangesAsync();
        return referencia;
    }
}
