// See https://aka.ms/new-console-template for more information
using Azure.Core;
using Azure.Storage.Queues;
using EllipticCurve.Utils;
using Google.Api.Gax;
using Google.Cloud.PubSub.V1;
using Google.Protobuf;
using SharedServerSide.Microservices;
using SharedServerSide.Storage;
using SharedServerSide.Storage.Blobs.BlobOperations;
using SharedServerSide.Storage.Queues;
using SharedServerSide.Storage.Tables.TableEntities;
using SharedServerSide.Tables;
using SkiaSharp;
using SS_FaceServicesVmCoordinator;
using SS_UploadAndDownloadMultipleFiles.Helpers;
using System.Diagnostics;
using System.Reflection;
using System.Text;

Console.WriteLine("Starting");


// ──► If the executable is launched with a single argument in the form
//      "partitionKey?rowKey", run face-services for that photo and exit.
if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
{
    Console.WriteLine("Found params: " + args[0]);
    var parts = args[0].Split('?', 2, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 2)
    {
        string pk = parts[0];
        string rk = parts[1];
        await RunPTE(pk, rk);
        return;             // all done
    }

    Console.WriteLine("Parameter format invalid. Expected \"<pk>?<rk>\".");
    return;
}

//#if DEBUG
////await RunPTE("PHOTOS:aquarelavix:53000BIOMEDESFA:", "1.Eventos:KIM-172:KIM_3376.jpg");
//var allPhotos = TableOperations.PhotosTable.Query<PhotoTableEntity>(x => x.PartitionKey == "PHOTOS:euphoria:27062025EFPMEDICINAUNICESUMARMGA20251NATALIAMI:").ToList();
//foreach (var p in allPhotos)
//{
//    Console.WriteLine($"Processing photo {p.PartitionKey} {p.RowKey} - {allPhotos.IndexOf(p)}/{allPhotos.Count}");
//    await RunPTE(p.PartitionKey, p.RowKey);
//}
////await RunPTE("PHOTOS:aquarelavix:53000BIOMEDESFA:", "1.Eventos:ALDECIR- 01:ALD_0001.JPG");
//return;
//#endif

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
		Console.WriteLine("Running check loop. Built in: " + creationDateString);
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

//async Task<bool> Run()
//{
//    Stopwatch sw = new Stopwatch();
//    sw.Start();

//    var message = await QueueOperations.PhotosToBeRecQueue.ReceiveMessageAsync();
//    if (message == null)
//        return false;
//    if (message.Value == null)
//        return false;
//    if (message.Value.DequeueCount > 5)
//    {
//        await QueueOperations.PhotosToBeRecQueue.DeleteMessageAsync(message.Value.MessageId, message.Value.PopReceipt);
//        return false;
//    }

//    Console.WriteLine($"Running rec for: {message.Value.Body.ToString()}");
//    var parts = message.Value.Body.ToString().Split('?');
//    if (parts.Length < 2)
//        return false;
//    var pk = parts[0];
//    var rk = parts[1];
//    var success = await RunPTE(pk, rk);
//    if(success)
//        await QueueOperations.PhotosToBeRecQueue.DeleteMessageAsync(message.Value.MessageId, message.Value.PopReceipt);

//    return success;
//}


async Task<bool> RunAsync()
{
    var sw = Stopwatch.StartNew();



    // Pull one message (non-blocking)
    PullResponse response = await GcloudPubSub.subscriber.PullAsync(
        subscription: GcloudPubSub.faceServicesSubscriptionName,
        returnImmediately: true, // <- este parâmetro está sendo deprecado e a GCloud vai parar de responder a ele em breve. Está tagado como problemático.
        maxMessages: 1);

    if (response.ReceivedMessages.Count == 0)
        return false;   // nothing to do


    var received = response.ReceivedMessages[0];
    string body = received.Message.Data.ToStringUtf8();
    string ackId = received.AckId;
    Console.WriteLine($"Running rec for: {body}");

    var parts = body.Split('?');
    if (parts.Length < 2)
    {
        // Corrupted payload – acknowledge so it doesn’t loop forever
        await GcloudPubSub.subscriber.AcknowledgeAsync(
            GcloudPubSub.faceServicesSubscriptionName,
            new[] { ackId });
        return false;
    }

    string pk = parts[0];
    string rk = parts[1];

    bool success = await RunPTE(pk, rk);

    await GcloudPubSub.subscriber.AcknowledgeAsync(
        GcloudPubSub.faceServicesSubscriptionName,
        new[] { ackId });
    

    return success;
}

async Task<bool> RunPTE(string pk, string rk)
{
    var pte = await TableOperations.GetPhotoTableEntity(pk, rk);
    if (pte == null)
        return false;
    var ptte = await TableOperations.GetProfessionalTaskTableEntity(pte.HiringCompany, pte.ClassCode);

    if (pte.Status == PhotoTableEntity.Statuses.SERVER_REC_COMPLETE)
        return true; // already processed


    var reducedContainerDestination = BlobOperations.GetPhotoContainerClient(ptte, pte, BlobOperations.PhotoStorageQualities.REDUCED);

    var blobClient = reducedContainerDestination.GetBlobClient(pte.BlobReduced);
    byte[] bytes;


    using (var ms = new MemoryStream())
    {
        await blobClient.DownloadToAsync(ms);
        bytes = ms.ToArray();
    }

    await StorageOperations.RunFaceServicesAndSaveResultsToBlobStorageAndPhotoTableEntity(bytes, ptte.EnableFaceRelevanceDetection == true, pte, reducedContainerDestination, true);

    await TableOperations.PhotosTable.UpsertEntityAsync(pte);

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


    return true;
}



