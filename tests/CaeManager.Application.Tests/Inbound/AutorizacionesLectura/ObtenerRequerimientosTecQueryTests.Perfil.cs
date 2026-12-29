using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

public partial class ObtenerRequerimientosTecQueryTests
{
    [Theory]
    [InlineData("PorPuesto")]
    [InlineData("PorActividad")]
    [InlineData("PorRiesgo")]
    public async Task Un_nivel_individual_solo_se_pide_a_la_asignacion_confirmada_del_Perfil(string capa)
    {
        var otra = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        _trabajadores.ListaTrabajadores.Add(otra);
        Asignar(trabajadores: [_asignado, otra]);
        var asignacion = _asignaciones.Asignaciones.Single(a => a.TrabajadorId == _asignado.Id);
        var nivel = Requisito("Formación individual", capa: capa) with { AsignacionPerfilId = asignacion.Id };
        _requisitos.Add(nivel);
        (await Leer()).Should().BeEmpty();

        _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        _asignaciones.FijarEstado(_contrato, otra.Id, EstadoAsignacionTrabajadorContrato.Confirmada);
        (await Leer()).Should().ContainSingle().Which.SujetoId.Should().Be(_asignado.Id);
        _requisitos[0] = nivel with { AsignacionPerfilId = Guid.NewGuid() };
        (await Leer()).Should().BeEmpty();
    }
}
