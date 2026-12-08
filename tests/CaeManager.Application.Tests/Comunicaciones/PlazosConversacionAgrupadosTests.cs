using CaeManager.Application.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// R-07: el calendario agrupado de la bandeja (<see cref="PlazosConversacionService.ObtenerCalendariosAsync"/>) da, hilo a
/// hilo, el mismo calendario que <see cref="PlazosConversacionService.ObtenerCalendarioAsync"/>, también para el hilo sin
/// Cliente empresarial (la clave nula no cabe en un diccionario) y sin perder la Empresa del hilo.
/// </summary>
public class PlazosConversacionAgrupadosTests
{
    private static readonly Guid PropietarioUno = Guid.NewGuid();
    private static readonly Guid PropietarioDos = Guid.NewGuid();
    private static readonly Guid ClienteEmpresarial = Guid.NewGuid();
    private static readonly Guid EmpresaConFestivo = Guid.NewGuid();
    private static readonly Guid EmpresaSinFestivo = Guid.NewGuid();

    [Fact]
    public async Task El_calendario_agrupado_coincide_con_el_de_cada_hilo_con_y_sin_Cliente_empresarial_y_con_su_Empresa()
    {
        // Un hilo se ancla a un Cliente empresarial o a una Empresa, nunca a los dos: los hilos sin Cliente empresarial solo se
        // distinguen por su Empresa, y agrupar solo por Cliente empresarial los mezclaría bajo la clave nula.
        var sinClienteNiEmpresa = Hilo(PropietarioUno, "Sin Cliente empresarial ni Empresa", null, null);
        var conFestivo = Hilo(PropietarioUno, "Empresa con festivo", null, EmpresaConFestivo);
        var sinFestivo = Hilo(PropietarioUno, "Empresa sin festivo", null, EmpresaSinFestivo);
        var conCliente = Hilo(PropietarioUno, "Cliente empresarial", ClienteEmpresarial, null);
        var conClienteRepetido = Hilo(PropietarioUno, "Mismo Cliente empresarial", ClienteEmpresarial, null);
        var deOtroPropietario = Hilo(PropietarioDos, "Otro Tenant propietario, misma Empresa", null, EmpresaConFestivo);
        Conversacion[] conversaciones = [sinClienteNiEmpresa, conFestivo, sinFestivo, conCliente, conClienteRepetido, deOtroPropietario];
        var contexto = new ContextoPorHilo();
        var plazos = new PlazosConversacionService(contexto, Options.Create(new CalendariosOperadorCaeOptions
        {
            Festivos = new() { [EmpresaConFestivo] = [new DateOnly(2026, 10, 23)] }
        }));

        var agrupado = await plazos.ObtenerCalendariosAsync(conversaciones, CancellationToken.None);

        contexto.Llamadas.Should().BeEquivalentTo(new (Guid, Guid?, Guid?)[]
        {
            (PropietarioUno, null, null),
            (PropietarioUno, null, EmpresaConFestivo),
            (PropietarioUno, null, EmpresaSinFestivo),
            (PropietarioUno, ClienteEmpresarial, null),
            (PropietarioDos, null, EmpresaConFestivo),
        }, "una resolución por coordenadas distintas de cada Tenant propietario, con la Empresa del hilo");
        agrupado.Keys.Should().BeEquivalentTo(conversaciones.Select(c => c.Id));
        foreach (var conversacion in conversaciones)
            Vence(agrupado[conversacion.Id]).Should().Be(Vence(await plazos.ObtenerCalendarioAsync(conversacion, CancellationToken.None)),
                conversacion.Asunto);
        agrupado[sinClienteNiEmpresa.Id].Should().BeNull("sin coordenadas el doble no determina Operador CAE");
        agrupado[conCliente.Id].Should().NotBeNull();
        agrupado[conFestivo.Id].Should().NotBeNull();
        Vence(agrupado[conFestivo.Id]).Should().NotBe(Vence(agrupado[sinFestivo.Id]),
            "el instrumento: la Empresa del hilo decide el Operador CAE y su festivo mueve el vencimiento");
    }

    private static Conversacion Hilo(Guid propietario, string asunto, Guid? clienteEmpresarial, Guid? empresa)
    {
        var conversacion = new Conversacion(asunto, clienteEmpresarial, empresaId: empresa);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(conversacion, propietario);
        return conversacion;
    }

    private static DateTimeOffset? Vence(CalendarioLaboralOperadorCae? calendario) => calendario is null
        ? null
        : PlazosConversacionService.Vencimiento(PrioridadConversacion.Normal, DateTimeOffset.Parse("2026-10-22T11:00:00+02:00"), calendario);

    /// <summary>
    /// Solo responde <see cref="IContextoOperativoConversacionService.ResolverAsync"/>: la resolución agrupada es la de la
    /// interfaz por defecto. El Operador CAE es la Empresa del hilo (o su Cliente empresarial si no tiene Empresa).
    /// </summary>
    private sealed class ContextoPorHilo : IContextoOperativoConversacionService
    {
        public List<(Guid Propietario, Guid? ClienteEmpresarial, Guid? Empresa)> Llamadas { get; } = [];

        public Task<OperacionDeConversacion?> ResolverAsync(Guid propietarioTenantId, Guid? clienteEmpresarialId, Guid? empresaId,
            CancellationToken cancellationToken)
        {
            Llamadas.Add((propietarioTenantId, clienteEmpresarialId, empresaId));
            var operador = empresaId ?? clienteEmpresarialId;
            return Task.FromResult<OperacionDeConversacion?>(operador is null ? null : new(operador.Value, Guid.NewGuid()));
        }

        public Task AvisarCriticaAsync(OperacionDeConversacion operacion, Guid eventoId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("El cálculo de plazos nunca genera avisos.");
    }
}
