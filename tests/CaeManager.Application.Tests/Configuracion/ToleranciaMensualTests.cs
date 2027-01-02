using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Commands.ActualizarParametroSistema;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Configuracion;

public sealed class ToleranciaMensualTests
{
    [Fact]
    public async Task El_plazo_solo_se_aplica_al_tipo_de_un_mes_del_mismo_Tenant_propietario()
    {
        var propietario = Guid.NewGuid();
        var parametros = new ParametroSistema(30, 15);
        parametros.Actualizar(30, 15, 11);
        Sellar(parametros, propietario);
        var contexto = new ConfiguracionQueryContextFalso();
        contexto.ListaParametrosSistema.Add(parametros);
        var catalogo = new TiposDocumentoQueryContextFalso();
        var mensual = Tipo(1, propietario);
        var ajeno = Tipo(1, Guid.NewGuid());
        var bimestral = Tipo(2, propietario);
        var sinPlazo = Tipo(null, propietario);

        var vigencia = await contexto.LeerVigenciaAsync(catalogo, default);

        vigencia.Tolerancia(mensual.Id).Should().Be(11);
        vigencia.Tolerancia(ajeno.Id).Should().BeNull();
        vigencia.Tolerancia(bimestral.Id).Should().BeNull();
        vigencia.Tolerancia(sinPlazo.Id).Should().BeNull();

        TipoDocumento Tipo(int? meses, Guid tenant)
        {
            var tipo = new TipoDocumento("Formación", meses, false, 1, AmbitoAplicacion.Trabajador);
            Sellar(tipo, tenant);
            catalogo.ListaTiposDocumento.Add(tipo);
            return tipo;
        }

        static void Sellar(EntidadConTenant entidad, Guid tenant) =>
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, tenant);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Un_plazo_no_positivo_se_rechaza_en_la_validacion_y_tambien_al_ejecutar_el_comando(int dias)
    {
        var comando = new ActualizarParametroSistemaCommand(60, 20, dias);
        var validador = new ActualizarParametroSistemaCommandValidator();
        var validacion = await validador.ValidateAsync(comando);
        validacion.Errors.Should().ContainSingle().Which.PropertyName.Should().Be(nameof(comando.ToleranciaMensualDias));

        var parametros = new ParametroSistema(30, 15);
        parametros.Actualizar(30, 15, 11);
        var unidad = new UnitOfWorkFalso();
        var handler = new ActualizarParametroSistemaCommandHandler(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"), new Repositorio(parametros), unidad);
        var rechazo = await handler.Handle(comando, default);
        rechazo.Error.Codigo.Should().Be("ParametroSistema.Invalido");
        parametros.ToleranciaMensualDias.Should().Be(11);
        parametros.UmbralAmbarDias.Should().Be(30);
        parametros.UmbralRojoDias.Should().Be(15);
        unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Omitir_el_plazo_al_cambiar_umbrales_no_restablece_el_valor_predeterminado()
    {
        var parametros = new ParametroSistema(30, 15);
        var handler = new ActualizarParametroSistemaCommandHandler(
            new CurrentUserServiceFalso(Guid.NewGuid(), "Administrador"), new Repositorio(parametros), new UnitOfWorkFalso());
        var validador = new ActualizarParametroSistemaCommandValidator();
        foreach (var comando in new[] { new ActualizarParametroSistemaCommand(30, 15, 1), new ActualizarParametroSistemaCommand(60, 20) })
        {
            (await validador.ValidateAsync(comando)).IsValid.Should().BeTrue();
            (await handler.Handle(comando, default)).EsExitoso.Should().BeTrue();
            parametros.ToleranciaMensualDias.Should().Be(1);
        }
        parametros.UmbralAmbarDias.Should().Be(60);
    }

    private sealed class Repositorio(ParametroSistema parametros) : IParametroSistemaRepository
    {
        public Task<ParametroSistema> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult(parametros);
        public void Agregar(ParametroSistema parametro) => throw new NotSupportedException();
        public Task<bool> SubirGeneracionPoliticaExtensionSiAcortaAsync(int? minutosInactividadSesion,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
