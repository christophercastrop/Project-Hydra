using CaeManager.Application.Centros.Commands.EditarCanalGestion;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// Cambiar la Plataforma CAE de un acceso no puede dejar como validado en la nueva lo que se validó en la anterior. Quien
/// la cambia dice si corrige una mal puesta o si el Centro ha cambiado de plataforma.
/// </summary>
public class CambiarPlataformaDelCanalTests
{
    private readonly ProveedorPlataformaCae _anterior = new("anterior", "Anterior");
    private readonly ProveedorPlataformaCae _nueva = new("nueva", "Nueva");
    private readonly ProveedoresPlataformaCaeQueryContextFalso _proveedores = new();
    private readonly AcreditacionDocumentoPlataformaRepositorioFalso _acreditaciones = new();
    private readonly CanalGestionDocumental _canal;

    public CambiarPlataformaDelCanalTests()
    {
        _proveedores.ListaProveedores.AddRange([_anterior, _nueva]);
        _canal = CanalGestionDocumental.DePlataforma(Guid.NewGuid(), "Acceso", _anterior.Id, null, null, null);
    }

    private AcreditacionDocumentoPlataforma Acreditacion(Action<AcreditacionDocumentoPlataforma> estado, Guid? canalId = null)
    {
        var acreditacion = new AcreditacionDocumentoPlataforma(Guid.NewGuid(), canalId ?? _canal.Id);
        estado(acreditacion);
        _acreditaciones.Acreditaciones.Add(acreditacion);
        return acreditacion;
    }

    private Task<CaeManager.Domain.Common.Result> EditarAsync(Guid proveedorId, MotivoCambioDeProveedor? motivo) =>
        new EditarCanalGestionCommandHandler(
                new UnCanal(_canal), new AlcanceDatosServiceFalso(tieneAccesoTotal: true), _proveedores,
                new CaeManager.Application.Documentos.Acreditacion.AcreditacionesDelCanalService(new DocumentosQueryContextFalso(), _acreditaciones),
                new UnitOfWorkFalso())
            .Handle(
                new EditarCanalGestionCommand(_canal.Id, "Acceso", proveedorId, null, null, null, null,
                    Version: _canal.Version, MotivoDelCambio: motivo),
                CancellationToken.None);

    private static string? Accion(IAccionAuditoriaPropia entidad) => entidad.ConsumirAccionAuditoria();

    [Fact]
    public async Task Sin_decir_el_motivo_no_se_cambia_nada()
    {
        var validada = Acreditacion(a => a.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar));

        var resultado = await EditarAsync(_nueva.Id, motivo: null);

        resultado.Error.Codigo.Should().Be("CanalGestion.MotivoDelCambioRequerido");
        _canal.ProveedorPlataformaCaeId.Should().Be(_anterior.Id);
        validada.Estado.Should().Be(EstadoAcreditacion.Aceptada);
    }

    [Fact]
    public async Task Si_el_Centro_cambia_de_plataforma_todo_vuelve_a_pendiente_de_subir_y_queda_registrado()
    {
        var subida = Acreditacion(a => a.MarcarSubida());
        var validada = Acreditacion(a => a.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar));
        var rechazada = Acreditacion(a => a.Rechazar(CausaRechazoAcreditacion.Otro, "Falta la firma", DateTime.UtcNow));
        var noPedida = Acreditacion(a => a.MarcarNoRequerida());
        var deOtroAcceso = Acreditacion(a => a.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar), Guid.NewGuid());

        var resultado = await EditarAsync(_nueva.Id, MotivoCambioDeProveedor.CambioDePlataforma);

        resultado.EsExitoso.Should().BeTrue();
        new[] { subida, validada, rechazada, noPedida }.Should().OnlyContain(a =>
            a.Estado == EstadoAcreditacion.PendienteDeSubir && a.Vigencia.EstaSinConfirmar);
        rechazada.HistorialRechazos.Should().ContainSingle();
        deOtroAcceso.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        Accion(validada).Should().Be(RegistroAuditoria.AccionPlataformaCambiada);
        Accion(_canal).Should().Be(RegistroAuditoria.AccionPlataformaCambiada);
    }

    [Fact]
    public async Task Corregir_una_plataforma_mal_puesta_conserva_lo_anotado_y_queda_registrado()
    {
        var validada = Acreditacion(a => a.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar));

        var resultado = await EditarAsync(_nueva.Id, MotivoCambioDeProveedor.CorreccionDeLaPlataforma);

        resultado.EsExitoso.Should().BeTrue();
        _canal.ProveedorPlataformaCaeId.Should().Be(_nueva.Id);
        validada.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        Accion(validada).Should().BeNull();
        Accion(_canal).Should().Be(RegistroAuditoria.AccionPlataformaCorregida);
    }

    [Fact]
    public async Task Con_la_misma_plataforma_no_se_pregunta_ni_se_toca_nada()
    {
        var validada = Acreditacion(a => a.MarcarAceptada(VigenciaEnPlataforma.SinConfirmar));

        var resultado = await EditarAsync(_anterior.Id, motivo: null);

        resultado.EsExitoso.Should().BeTrue();
        validada.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        Accion(_canal).Should().BeNull();
    }

    private sealed class UnCanal(CanalGestionDocumental canal) : ICanalGestionDocumentalRepository
    {
        public Task<CanalGestionDocumental?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(canal.Id == id ? canal : null);

        public Task<IReadOnlyList<CanalGestionDocumental>> ObtenerPorCentroAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Agregar(CanalGestionDocumental nuevo) => throw new NotSupportedException();
    }
}
