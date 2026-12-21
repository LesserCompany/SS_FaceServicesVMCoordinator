using SharedServerSideClassLibrary.Recognition;
using Google.Cloud.PubSub.V1;
using Google.Protobuf;
using SharedServerSide.Microservices;
using SharedServerSide.Storage;
using SharedServerSide.Storage.Blobs.BlobOperations;
using SharedServerSide.Storage.Tables.TableEntities;
using SharedServerSide.Tables;
using SharedServerSide.Tables.TableEntities;
using SharedServerSideClassLibrary.Storage.Databases.Postgre.Models;
using SharedServerSideClassLibrary.Storage.Databases.Postgre.Operations;
using SS_UploadAndDownloadMultipleFiles.Helpers;
using System.Diagnostics;
using System.Reflection;

// Marcador de versão: troque a cada publicação que mude o comportamento, para conferir no log da VM qual
// imagem está rodando.
const string CoordinatorVersion = "2026-12-22 enquadramento-automatico";
Console.WriteLine("Starting — versão " + CoordinatorVersion);
CheckRequiredEnvironmentVariables();


// ──► If the executable is launched with a single argument, run face-services for that photo
//     and exit. Two formats: a bare bigint (Postgres pipeline, Photo.Id — era Guid antes do
//     redesenho de schema que trocou Photo.Id pra bigint) ou o legado "partitionKey?rowKey"
//     (Table Storage pipeline).
if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
{
    Console.WriteLine("Found params: " + args[0]);

    if (long.TryParse(args[0], out var argPhotoId))
    {
        await RunPTEPostgres(argPhotoId);
        return;
    }

    var parts = args[0].Split('?', 2, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 2)
    {
        string pk = parts[0];
        string rk = parts[1];
        await RunPTE(pk, rk);
        return;             // all done
    }

    Console.WriteLine("Parameter format invalid. Expected a bigint or \"<pk>?<rk>\".");
    return;
}

string creationDateString = "";
try
{
	var creationDate = System.IO.File.GetLastWriteTime(Assembly.GetExecutingAssembly().Location);
	creationDateString = creationDate.ToShortDateString() + " " + creationDate.ToShortTimeString();
}
catch
{

}

while (true)
{
	try
	{
		Console.WriteLine("Running check loop. Versão " + CoordinatorVersion + ". Built in: " + creationDateString);
		bool success = await RunAsync();
		if (!success) 
			await Task.Delay(1000);

	} catch (Exception ex)
	{
		Console.Write(ex.ToString());
		Console.Write(ex.StackTrace);
		await Task.Delay(1000);
	}
}

async Task<bool> RunAsync()
{
    var sw = Stopwatch.StartNew();

    //Pull one message(non - blocking)
    PullResponse response = await GcloudPubSub.subscriber.PullAsync(
        subscription: GcloudPubSub.faceServicesSubscriptionNameV2,
        maxMessages: 1);

    if (response.ReceivedMessages.Count == 0)
        return false;   // nothing to do


    var received = response.ReceivedMessages[0];
    string body = received.Message.Data.ToStringUtf8();
    string ackId = received.AckId;
    Console.WriteLine($"Running rec for: {body}");

    // Payload agora vem em 2 formatos possíveis: um bigint puro (Photo.Id, pipeline Postgres/V3 —
    // ver PgService.Photos.UploadV3.cs) ou o antigo "partitionKey?rowKey" (pipeline Table Storage).
    bool success;
    if (long.TryParse(body, out var photoId))
    {
        success = await RunPTEPostgres(photoId);
    }
    else
    {
        var parts = body.Split('?');
        if (parts.Length < 2)
        {
            // Corrupted payload – acknowledge so it doesn’t loop forever
            await GcloudPubSub.subscriber.AcknowledgeAsync(
                GcloudPubSub.faceServicesSubscriptionNameV2,
                new[] { ackId });
            return false;
        }

        string pk = parts[0];
        string rk = parts[1];
        success = await RunPTE(pk, rk);
    }

    await GcloudPubSub.subscriber.AcknowledgeAsync(
        GcloudPubSub.faceServicesSubscriptionNameV2,
        new[] { ackId });

    return success;

    //DEBUG
    //    string company = "test";
    //    //string classCode = "03_06_2026__13_25_rec_facial6";
    //    string classCode = "29_05_2026__00_34_rec_facial5";


    //    var photos = await TableOperations.GetPhotosTableEntities(company, classCode);

    //    foreach (var photo in photos)
    //    {
    //        var msg = photo.PartitionKey + "?" + photo.RowKey;
    //        var parts = msg.Split('?');

    //        string pk = parts[0];
    //        string rk = parts[1];

    //        bool success = await RunPTE(pk, rk);
    //    }


    //    return true;
}

// Formato "partitionKey?rowKey" identifica sempre uma foto do Table Storage (pipeline V1/V2
// legado) — o pipeline Postgres/V3 manda o Guid puro (Photo.Id), já roteado direto pra
// RunPTEPostgres em RunAsync/no parse de args[0] antes de chegar aqui.
async Task<bool> RunPTE(string pk, string rk)
{
    var pte = await TableOperations.GetPhotoTableEntity(pk, rk);
    if (pte == null)
        return false;
    var ptte = await TableOperations.GetProfessionalTaskTableEntity(pte.HiringCompany, pte.ClassCode);

    if (pte.Status == PhotoTableEntity.Statuses.SERVER_REC_COMPLETE)
        return true; // already processed

    var reducedContainerDestination = BlobOperations.GetPhotoContainerClient(ptte, pte, BlobOperations.PhotoStorageQualities.REDUCED);

    if (string.IsNullOrEmpty(pte.BlobReduced))
        return false;

    var blobClient = reducedContainerDestination.GetBlobClient(pte.BlobReduced);
    byte[] bytes;


    using (var ms = new MemoryStream())
    {
        await blobClient.DownloadToAsync(ms);
        bytes = ms.ToArray();
    }

    await StorageOperations.RunFaceServicesV2AndSaveResultsToBlobStorageAndPhotoTableEntity(bytes, ptte.EnableFaceRelevanceDetection == true, pte, reducedContainerDestination, true);

    await TableOperations.PhotosTable.UpsertEntityAsync(pte);

    await PublishAutoTreatmentIfNeeded(ptte, pte);

    return true;
}

async Task<bool> RunPTEPostgres(long photoId)
{
    var photo = await PgService.GetPhoto(photoId);
    if (photo == null)
        return false;

    var ptte = await PgService.GetTaskTableEntityByCollectionId(photo.CollectionId);
    if (ptte == null)
        return false;

    if (photo.Status == PhotoStatus.SERVER_REC_COMPLETE)
        return true; // already processed

    // BlobOperations.GetPhotoContainerClient/PublishAutoTreatmentIfNeeded exigem o tipo concreto
    // PhotoTableEntity (compartilhado com o pipeline Table Storage) — reconstruído aqui a partir dos
    // dados reais (ptte.companyUsername/classCode/StorageLocation + photo.ShortPath), o que também
    // recalcula PartitionKey/RowKey corretamente pra PublishAutoTreatmentIfNeeded continuar mandando
    // o formato de sempre pros tópicos de autotratamento.
    var pte = new PhotoTableEntity(ptte.companyUsername, ptte.classCode, photo.ShortPath, ptte.StorageLocation);

    var reducedContainerDestination = BlobOperations.GetPhotoContainerClient(ptte, pte, BlobOperations.PhotoStorageQualities.REDUCED);

    var collection = await PgService.GetCollectionById(photo.CollectionId);
    if (collection == null)
        return false;

    // [PEDIDO DO USUÁRIO 2026-12-01] HD quando existe (coleção HD), senão a reduzida — que em coleção não HD
    // é o próprio HD. O bbox é gravado no espaço de OriginalWidth/OriginalHeight pelas funções abaixo.
    // Ver SharedServerSide StorageOperations.RecognitionImage.cs.
    var image = await StorageOperations.DownloadBestRecognitionImage(photo, collection);
    if (image == null)
        return false;
    byte[] bytes = image.Bytes;
    Console.WriteLine($"photoId={photoId}: reconhecimento na imagem {image.Quality} ({bytes.Length} bytes).");

    // RunFaceServicesV3AndSaveResultsToPostgres/RunFaceServicesV1AndSaveResultsToPostgres já gravam
    // photo (Status, RecData0, PhotoFaces) via PgService no final — sem upsert extra aqui, diferente
    // do fallback de Table Storage acima.

    // [FIX DE EMERGÊNCIA — 2026-09-22/23, PEDIDO DO USUÁRIO] Só RecognitionVersion=="2.0" explícito usa
    // o deepface-service (V2/SFace). "1.0", null ou qualquer outro valor vai pro serviço V1 (Facenet +
    // FaceRecognition — instância local nas portas 8083/8084, Cloud Run V1 como fallback; ver
    // MicroservicesResolver.GetFacenetEndpoint) via RunFaceServicesV1AndSaveResultsToPostgres
    // (StorageOperations.UploadPhotoV3.cs) — ver lá os detalhes de por que isso é seguro (TypeCode 10
    // vs 11, reaproveitamento da coluna EmbeddingSFace pra guardar o embedding do FaceRecognition).
    // Motivo: a calibração do SFace contra o V1 não fechou — ver
    // C:\Users\claud\Desktop\calibrarv2\PIPELINE_MAP.md, seções 6/7.
    // [2026-12-04] "3.0" também cai aqui: mesmo caminho do V1, mas RunFaceServicesV1AndSaveResultsToPostgres escolhe
    // os serviços pela versão da coleção (RecognitionVersions.UsesFinetunedWeights) -> facenet-v3/facerec-v3 locais
    // (8087/8088), reserva Cloud Run facenet-v3/facerec-v3. Nunca o V1.
    if (!RecognitionVersions.UsesDeepface(ptte.RecognitionVersion))
    {
        Console.WriteLine($"photoId={photoId} ({ptte.companyUsername}/{ptte.classCode}): reconhecimento {RecognitionVersions.Describe(ptte.RecognitionVersion)}.");
        await StorageOperations.RunFaceServicesV1AndSaveResultsToPostgres(bytes, ptte.EnableFaceRelevanceDetection == true, photo, reducedContainerDestination, true);
    }
    else
        await StorageOperations.RunFaceServicesV3AndSaveResultsToPostgres(bytes, ptte.EnableFaceRelevanceDetection == true, photo, reducedContainerDestination, true);

    // [PEDIDO DO USUÁRIO 2026-12-21] Enquadramento automático (pedido do Lucas): depois do reconhecimento (que já
    // preencheu photo.AutoSuggestedRotation), a mesma imagem vai ao container auto-framing da VM e a sugestão é gravada
    // em Photos.FramingRectAISuggestion. Falha aqui não derruba o reconhecimento: a foto só fica sem sugestão.
    await FramePhotoIfNeeded(photo, bytes);

    // Pipeline Postgres: a foto processada aqui só existe no Postgres, então o autotratamento 2.0
    // tem que ir pros tópicos V3 (não pros V2, que servem só o pipeline Table Storage legado) — ver
    // PublishAutoTreatmentIfNeededPostgres abaixo.
    await PublishAutoTreatmentIfNeededPostgres(ptte, pte);

    return true;
}

async Task FramePhotoIfNeeded(Photo photo, byte[] bytes)
{
    if (!AutoFramingClient.ShouldFrame(photo))
        return;
    var sw = Stopwatch.StartNew();
    try
    {
        var r = await AutoFramingClient.FramePhoto(bytes, photo.ShortPath);
        if (r == null)
        {
            Console.WriteLine($"photoId={photo.Id}: auto-framing indisponível, foto sem sugestão de enquadramento.");
            return;
        }
        await PgService.SavePhotoFramingRectAI(photo.Id, r.FramingRect, r.PCrop);
        Console.WriteLine($"photoId={photo.Id}: enquadramento {(r.Crop ? r.FramingRect : "manter inteira")} (pCrop={r.PCrop}) em {sw.ElapsedMilliseconds} ms.");
    }
    catch (Exception e)
    {
        Console.WriteLine($"photoId={photo.Id}: falha no auto-framing ({sw.ElapsedMilliseconds} ms): {e.Message}");
    }
}

async Task PublishAutoTreatmentIfNeeded(ProfessionalTaskTableEntity ptte, PhotoTableEntity pte)
{
    if (ptte.AutoTreatment == true)
    {
        PubsubMessage message = new PubsubMessage { Data = ByteString.CopyFromUtf8(pte.PartitionKey + "?" + pte.RowKey) };
        if (ptte.AutoTreatmentVersion == null || ptte.AutoTreatmentVersion == "1.0")
        {
            GcloudPubSub.publisher.Publish(GcloudPubSub.generalAutoTreatmentTopicName, new[] { message });
        }
        else if (ptte.AutoTreatmentVersion == "2.0")
        {
            // version 2.0 processes both steps in parallel because only facial enhancement generates a new image. General color correction returns a json with the color correction values and these are applied client-side.
            GcloudPubSub.publisher.Publish(GcloudPubSub.generalAutoTreatmentTopicNameV2, new[] { message });
            GcloudPubSub.publisher.Publish(GcloudPubSub.faceEnhancementTopicNameV2, new[] { message });
        }
    }
}

// Versão pro pipeline 100% Postgres (RunPTEPostgres): a foto que sai do reconhecimento V3 só
// existe no Postgres, nunca no Table Storage. O autotratamento 2.0 desse pipeline usa os tópicos
// V3 (general-auto-treatment-v3 / facial-enhancement-v3), consumidos por AutoTreatmentControllerV2;
// os tópicos V2 seguem servindo só o pipeline Table Storage legado (PublishAutoTreatmentIfNeeded
// acima). A mensagem carrega "PartitionKey?RowKey?v2" — o 3º segmento "v2" sinaliza pro consumidor
// que a foto é Postgres-only (mesmo formato/marca que PgService.Photos.UploadV3.cs e
// PgService.ReenqueueClass.cs já publicam; PhotoTableEntity.TryParsePartitionKey/ParseRowKey
// decodificam pk/rk do lado de lá). Espelha exatamente o galho `else` de
// ShouldRunFaceServicesMicroservices em PgService.Photos.UploadV3.cs — antes essa etapa
// pós-reconhecimento caía em PublishAutoTreatmentIfNeeded e mandava tudo pros tópicos V2, então
// fotos subidas pelo fluxo normal (upload único, turma não separada) nunca chegavam no tratamento 2.0.
async Task PublishAutoTreatmentIfNeededPostgres(ProfessionalTaskTableEntity ptte, PhotoTableEntity pte)
{
    if (ptte.AutoTreatment != true)
        return;

    PubsubMessage message = new PubsubMessage { Data = ByteString.CopyFromUtf8(pte.PartitionKey + "?" + pte.RowKey + "?" + "v2") };
    if (ptte.AutoTreatmentVersion == null || ptte.AutoTreatmentVersion == "1.0")
    {
        GcloudPubSub.publisher.Publish(GcloudPubSub.generalAutoTreatmentTopicName, new[] { message });
    }
    else if (ptte.AutoTreatmentVersion == "2.0")
    {
        // version 2.0 processes both steps in parallel because only facial enhancement generates a new image. General color correction returns a json with the color correction values and these are applied client-side.
        GcloudPubSub.publisher.Publish(GcloudPubSub.generalAutoTreatmentTopicNameV3, new[] { message });
        GcloudPubSub.publisher.Publish(GcloudPubSub.faceEnhancementTopicNameV3, new[] { message });
    }
    else if (ptte.AutoTreatmentVersion == SharedServerSideClassLibrary.Storage.Queues.AutoTreatmentVersions.ColorMap)
    {
        // 3.0 (21/12/2026): mapa de cores (P10) na fila própria + realce facial na mesma fila do 2.0. Mesma regra do
        // upload (PhotoProcessingMessages.AutoTreatmentTopics).
        foreach (var topic in SharedServerSideClassLibrary.Storage.DirectUploads.PhotoProcessingMessages.AutoTreatmentTopics(ptte.AutoTreatmentVersion))
            GcloudPubSub.publisher.Publish(topic, new[] { message });
    }
}




// Confere, sem imprimir valores, se o container recebeu as variáveis que a lib exige (vêm do .env pelo compose.yml).
// Só avisa: o loop segue rodando, e cada foto falha com a mensagem da própria lib se faltar algo.
static void CheckRequiredEnvironmentVariables()
{
    var problems = new List<string>();

    const string gcpVar = "LETSPIC_GCLOUD_SERVICE_ACCOUNT_JSON";
    var gcpJson = Environment.GetEnvironmentVariable(gcpVar);
    if (string.IsNullOrWhiteSpace(gcpJson))
        problems.Add($"{gcpVar} ausente (sem ela não há acesso aos buckets)");
    else
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(gcpJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("private_key", out _) || !root.TryGetProperty("client_email", out _))
                problems.Add($"{gcpVar} sem private_key/client_email (não é a chave de uma conta de serviço)");
        }
        catch (System.Text.Json.JsonException)
        {
            problems.Add($"{gcpVar} não é um JSON válido (no .env precisa estar numa linha só)");
        }
    }

    var mode = Environment.GetEnvironmentVariable("LETSPIC_POSTGRES_CONNECTION_MODE");
    var postgresVars = string.Equals(mode, "DoubleConnection", StringComparison.OrdinalIgnoreCase)
        ? new[] { "LETSPIC_SERVELESS_POSTGRES_AURORA_READER", "LETSPIC_SERVELESS_POSTGRES_AURORA_WRITER" }
        : new[] { "LETSPIC_SERVELESS_POSTGRES_CLOUDSQL" };
    foreach (var v in postgresVars)
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v)))
            problems.Add($"{v} ausente (modo Postgres {(string.IsNullOrWhiteSpace(mode) ? "OnlyConnection (padrão)" : mode)})");

    if (problems.Count == 0)
        Console.WriteLine($"[Variáveis] OK — {gcpVar} e Postgres ({string.Join(", ", postgresVars)}) presentes.");
    else
        Console.WriteLine("[Variáveis] PROBLEMA — " + string.Join("; ", problems));
}
