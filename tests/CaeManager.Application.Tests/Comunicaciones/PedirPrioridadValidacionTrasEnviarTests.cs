using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Comunicaciones.Commands.PedirPrioridadValidacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>La petición de prioridad ya enviada no se devuelve como error aunque no se pueda anotar: invitaría a repetirla.</summary>
public class PedirPrioridadValidacionTrasEnviarTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Con_el_correo_enviado_no_devuelve_error_aunque_se_cancele_o_falle_el_guardado(bool fallaElGuardado, bool circuitoCerrado)
    {
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Nave Norte");
        var centros = new CentrosQueryContextFalso();
        centros.ListaCentros.Add(centro);
        var integraciones = new IntegracionesQueryContextFalso();
        integraciones.ConexionesLista.Add(new ConexionIntegracion("cae@tenant.test", "Buzón del Tenant").Verificada());
        using var corte = new CancellationTokenSource();
        var unidad = new UnidadQueAtiendeALaCancelacion { Fallo = fallaElGuardado ? new InvalidOperationException("La base no responde.") : null };
        var descarte = new DescarteCambiosPendientesFalso { Liberado = circuitoCerrado };
        var trazas = new RegistroQueCapturaTodo<PedirPrioridadValidacionCommandHandler>();
        var solicitudes = new Solicitudes(corte.Cancel);
        var mediador = new MediatorFalso { Respuesta = Result.Exito(Guid.NewGuid()) };

        var resultado = await new PedirPrioridadValidacionCommandHandler(
                centros, integraciones, solicitudes, new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(Guid.NewGuid()), mediador, unidad,
                descarte, trazas)
            .Handle(new PedirPrioridadValidacionCommand(centro.Id, ["prl@centro.test"], "Asunto", "<p>Cuerpo</p>"), corte.Token);

        resultado.EsExitoso.Should().BeTrue();
        var mensaje = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<EnviarMensajeNuevoCommand>().Which;
        mensaje.Origen.Should().Be(OrigenSalidaComunicacion.PrioridadValidacion);
        mensaje.CentroPrioridadId.Should().Be(centro.Id);
        corte.IsCancellationRequested.Should().BeTrue("control: la persona salió de la pantalla con el correo ya enviado");
        solicitudes.Agregadas.Should().ContainSingle();
        unidad.Guardados.Should().Be(fallaElGuardado ? 0 : 1);
        descarte.VecesDescartado.Should().Be(fallaElGuardado ? 1 : 0);
        trazas.Entradas.Should().HaveCount(fallaElGuardado ? 1 : 0);
    }

    /// <summary>La persona sale de la pantalla cuando el correo ya está enviado y la solicitud se va a anotar.</summary>
    private sealed class Solicitudes(Action alAgregar) : ISolicitudPrioridadDocumentoRepository
    {
        public List<SolicitudPrioridadDocumento> Agregadas { get; } = [];

        public void Agregar(SolicitudPrioridadDocumento solicitud)
        {
            Agregadas.Add(solicitud);
            alAgregar();
        }
    }

    private sealed class UnidadQueAtiendeALaCancelacion : IUnitOfWork
    {
        public Exception? Fallo { get; init; }
        public int Guardados { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Fallo is not null)
                throw Fallo;
            Guardados++;
            return Task.FromResult(1);
        }
    }
}
