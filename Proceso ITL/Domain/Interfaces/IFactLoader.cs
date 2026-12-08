namespace OpinionesETL.Worker.Domain.Interfaces;

public record FactLoadResult(
    int EvaluadosEnStaging,
    int OmitidosDuplicadosOInvalidos,
    int CargadosEnFact);

public interface IFactLoader
{
    Task<FactLoadResult> LoadFactsAsync(CancellationToken cancellationToken);
}