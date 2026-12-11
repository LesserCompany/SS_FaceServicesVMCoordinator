# SS_FaceServicesVMCoordinator (V2)

Coordinator que roda nas VMs de reconhecimento facial: lê as mensagens da assinatura Pub/Sub
`face-services-v2-sub` e processa uma foto por vez, chamando os containers de modelo da própria VM.

## O que roda em cada VM

As VMs pertencem ao grupo `deepface-service-template-17-instance-group-v1v2v3` (projeto `lesser`,
zona `us-east1-c`). Ao ligar, o crontab (`@reboot`) executa o `start-service.sh`, que busca os
segredos no Secret Manager, roda `docker compose pull` e sobe o `docker-compose.yml` deste repositório.

| Serviço | Porta na VM | Para quê |
|---|---|---|
| `deepface-service` | 8081 | Reconhecimento 2.0 |
| `classifyfacerelevance` | 8082 | Relevância dos rostos |
| `facenet-v1` / `facerec-v1` | 8083 / 8084 | Reconhecimento 1.0 |
| `facenet-v3` / `facerec-v3` | 8087 / 8088 | Reconhecimento 3.0 (pesos finetuned) |
| `face-unified` (bloco comentado no compose até a imagem ser publicada) | 8089 | Reconhecimento 3.1: Facenet + FaceRecognition finetuned num container só, uma chamada por foto |
| `vm-coordinator-v2` e `vm-coordinator-v2-b` | — | Dois coordinators iguais (ver abaixo) |

A porta 8089 é a que o coordinator procura para o 3.1 (serviço unificado, repositório `ss-face-services-v1`, pasta
`unified/`). Enquanto o bloco estiver comentado, uma coleção 3.1 é atendida só pelo Cloud Run `face-unified`.

As portas 8087/8088 são as que o coordinator procura para o 3.0 (`MicroservicesResolver`, na
SharedServerSide). Se o compose publicar outras portas, o coordinator não encontra os containers
locais e manda todas as fotos 3.0 para o Cloud Run (`facenet-v3`/`facerec-v3`), muito mais lento.
Foi o que aconteceu em 2026-12-04, com as portas 8085/8086.

## Dois coordinators por VM

Desde 2026-12-05 o compose sobe dois coordinators: `vm-coordinator-v2` e `vm-coordinator-v2-b`.
O segundo é cópia exata do primeiro, só muda o nome.

- **Por quê:** cada coordinator puxa uma mensagem por vez. Com dois, a VM processa 2 fotos ao mesmo
  tempo: enquanto uma espera download, banco ou upload, a outra usa os modelos.
- **Memória:** os dois usam os mesmos containers de modelo, então não há modelo duplicado. Em
  produção a VM (8 GB) fica em 45–50% de memória com os modelos do 1.0 carregados.
- **Ganho medido:** em 120 fotos numa `e2-standard-2`, de ~850 para ~1.500 fotos/hora por VM. Em
  produção, ~1.360 fotos/hora por VM com a fila cheia.
- **Para voltar a 1 foto por vez:** apague o bloco `vm-coordinator-v2-b` do `docker-compose.yml`.

Ao mudar o bloco `vm-coordinator-v2` (imagem, variáveis, `depends_on`), repita a mudança no
`vm-coordinator-v2-b`.

## O que depende do template do GCP (fora deste repositório)

O ganho dos dois coordinators depende de a VM expor **2 threads** (`threadsPerCore: 2` em
`advancedMachineFeatures`). Isso fica no instance template, não aqui.

| Item | Em produção desde 2026-12-05 |
|---|---|
| Instance template | `deepface-service-template-19` (`threadsPerCore: 2`) |
| Imagem de boot | `deepface-service-boot-image-19` |
| Template anterior (1 thread visível, 1 coordinator) | `deepface-service-template-18` |

Com 1 thread visível os dois coordinators ainda funcionam, mas o ganho cai para cerca de
1.200 fotos/hora por VM.

## Como uma mudança chega às VMs

- **Código do coordinator:** publique o projeto e rode o `publish_to_gcloud.ps1`, que envia a imagem
  `ss_face_services_vm_coordinator_v2:latest`. Cada VM baixa a imagem nova quando liga
  (`docker compose pull`); as que já estão ligadas continuam com a anterior.
- **`docker-compose.yml` e `start-service.sh`:** ficam gravados na imagem de boot, em
  `/home/claudiodenner2/deepface_service/`. Mudar aqui no repositório não muda as VMs. É preciso
  atualizar os arquivos na VM base (`deepface-service`, `us-east1-d`), gerar uma nova imagem de boot,
  criar um novo template e apontar o grupo para ele.

## Segredos

O `start-service.sh` lê `LETSPIC_SERVELESS_POSTGRES_CLOUDSQL` e `LETSPIC_GCLOUD_SERVICE_ACCOUNT_JSON`
do Secret Manager e os passa ao compose. Para rodar fora da VM, copie `.env.example` para `.env`
(nunca commitado) e preencha os valores.
