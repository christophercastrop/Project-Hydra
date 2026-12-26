using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Trabajadores;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Trabajadores;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;

namespace CaeManager.Application.Tests.Inbound.Trabajadores;

public class ImportarTrabajadoresTecCarteraTests
{
    [Fact]
    public async Task La_importacion_exige_visibilidad_de_gestion_sobre_la_Empresa_propia_antes_de_enviar_el_alta()
    {
        var tenantId = Guid.NewGuid();
        var usuarioId = Guid.NewGuid();
        var usuario = new AdministradorDelTec(usuarioId, tenantId);
        var tenant = new TenantActualFijoFalso(tenantId);
        var sesion = new SesionPrivilegiadaAusente();
        var administradores = new AdministradoresDelTenantFalsos().Con(usuarioId, tenantId);
        var propia = TenantDeEntidad.Fijar(new Empresa("Empresa de prueba"), tenantId);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(propia);
        var trabajadores = new TrabajadorRepositorioFalso();
        var trabajadorId = Guid.NewGuid();
        var emisor = new MediatorFalso { Respuesta = Result.Exito(trabajadorId) };

        // La cuenta propia y la autoridad de carga masiva siguen vigentes. Solo cambia la lista de gestión.
        // El Administrador suele tener acceso total: el alcance acotado se fuerza para fijar que el comando lo respeta.
        var otraEmpresa = Guid.NewGuid();
        AlcanceDatosServiceFalso Visibilidad(params Guid[] gestion) =>
            new(tieneAccesoTotal: false, empresaIdsVisibles: [propia.Id, otraEmpresa], empresaIdsParaGestion: gestion);
        var alcance = new AlcanceMemoizadoFalso(Visibilidad(otraEmpresa));
        var handler = new ImportarTrabajadoresTecCommandHandler(
            new AutorizacionInbound(usuario), sesion, new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuarioId)),
            usuario, tenant, administradores, new AutorizacionEscrituraEfectiva(usuario, sesion, tenant),
            empresas, alcance, trabajadores, emisor, new PuertaAccesoDatos(), alcance);
        var comando = new ImportarTrabajadoresTecCommand(propia.Id,
            [new FilaTrabajadorTec(2, "Persona", "De Prueba", "00000001R", "Cuenta ajena")], Ejecutar: true);

        var denegada = await handler.Handle(comando, CancellationToken.None);

        denegada.EsFallido.Should().BeTrue();
        denegada.Error.Should().Be(ImportarTrabajadoresTecCommandHandler.EmpresaNoDisponible);
        trabajadores.DnisConsultadosEnPapelera.Should().BeEmpty();
        trabajadores.Trabajadores.Should().BeEmpty();
        emisor.Enviados.Should().BeEmpty();

        alcance.Sustituir(Visibilidad(otraEmpresa, propia.Id));
        var permitida = await handler.Handle(comando, CancellationToken.None);

        permitida.EsExitoso.Should().BeTrue();
        var fila = permitida.Valor.Filas.Should().ContainSingle().Which;
        fila.Resultado.Should().Be(ResultadoAltaTrabajadorTec.Creada);
        fila.TrabajadorCreadoId.Should().Be(trabajadorId);
        var enviado = emisor.Enviados.Should().ContainSingle().Which;
        var alta = enviado.Should().BeOfType<CrearTrabajadorCommand>().Which;
        alta.EmpresaId.Should().Be(propia.Id);
    }

    private sealed class AdministradorDelTec(Guid usuarioId, Guid tenantId)
        : CurrentUserServiceFalso(usuarioId, "Administrador", tenantId), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(PapelActivo.TenantDeOrigen);
    }
}
