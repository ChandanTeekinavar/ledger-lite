{{- define "ledger-lite.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 40 | trimSuffix "-" -}}
{{- end -}}

{{- define "ledger-lite.fullname" -}}
{{- if .Values.fullnameOverride -}}
{{- .Values.fullnameOverride | trunc 40 | trimSuffix "-" -}}
{{- else -}}
{{- $name := default .Chart.Name .Values.nameOverride -}}
{{- if contains $name .Release.Name -}}
{{- .Release.Name | trunc 40 | trimSuffix "-" -}}
{{- else -}}
{{- printf "%s-%s" .Release.Name $name | trunc 40 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{/* Call with (dict "root" $ "component" "api") */}}
{{- define "ledger-lite.componentName" -}}
{{- printf "%s-%s" (include "ledger-lite.fullname" .root) .component -}}
{{- end -}}

{{- define "ledger-lite.selectorLabels" -}}
app.kubernetes.io/name: {{ include "ledger-lite.name" .root }}
app.kubernetes.io/instance: {{ .root.Release.Name }}
app.kubernetes.io/component: {{ .component }}
{{- end -}}

{{- define "ledger-lite.labels" -}}
{{ include "ledger-lite.selectorLabels" . }}
helm.sh/chart: {{ printf "%s-%s" .root.Chart.Name .root.Chart.Version | replace "+" "_" }}
app.kubernetes.io/version: {{ .root.Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .root.Release.Service }}
app.kubernetes.io/part-of: ledgerlite
{{- end -}}

{{/* Application image: repository:(tag or appVersion) */}}
{{- define "ledger-lite.image" -}}
{{- printf "%s:%s" .image.repository (default .root.Chart.AppVersion .image.tag) -}}
{{- end -}}

{{/* Third-party image: repository[:tag][@digest] */}}
{{- define "ledger-lite.depImage" -}}
{{- .repository }}{{ with .tag }}:{{ . }}{{ end }}{{ with .digest }}@{{ . }}{{ end -}}
{{- end -}}

{{- define "ledger-lite.minioEnabled" -}}
{{- if and (eq .Values.cloudProvider "local") .Values.minio.enabled -}}true{{- end -}}
{{- end -}}

{{- define "ledger-lite.podSecurityContext" -}}
runAsNonRoot: true
runAsUser: {{ .uid }}
runAsGroup: {{ .gid }}
{{- if .fsGroup }}
fsGroup: {{ .gid }}
{{- end }}
seccompProfile:
  type: RuntimeDefault
{{- end -}}

{{- define "ledger-lite.containerSecurityContext" -}}
allowPrivilegeEscalation: false
readOnlyRootFilesystem: true
capabilities:
  drop: [ALL]
{{- end -}}

{{- define "ledger-lite.podDefaults" -}}
automountServiceAccountToken: false
enableServiceLinks: false
{{- with .Values.dnsConfig }}
dnsConfig:
  {{- toYaml . | nindent 2 }}
{{- end }}
{{- with .Values.global.imagePullSecrets }}
imagePullSecrets:
  {{- toYaml . | nindent 2 }}
{{- end }}
{{- end -}}

{{- define "ledger-lite.scheduling" -}}
{{- with .nodeSelector }}
nodeSelector:
  {{- toYaml . | nindent 2 }}
{{- end }}
{{- with .tolerations }}
tolerations:
  {{- toYaml . | nindent 2 }}
{{- end }}
{{- with .affinity }}
affinity:
  {{- toYaml . | nindent 2 }}
{{- end }}
{{- end -}}

{{/* Secret names: the chart's own Secret, or the one the user supplies. */}}
{{- define "ledger-lite.databaseSecret" -}}
{{- if and (not .Values.postgresql.enabled) .Values.externalDatabase.existingSecret -}}
{{- .Values.externalDatabase.existingSecret -}}
{{- else -}}
{{- include "ledger-lite.fullname" . }}-database
{{- end -}}
{{- end -}}

{{- define "ledger-lite.redisSecret" -}}
{{- if and (not .Values.valkey.enabled) .Values.externalRedis.existingSecret -}}
{{- .Values.externalRedis.existingSecret -}}
{{- else -}}
{{- include "ledger-lite.fullname" . }}-redis
{{- end -}}
{{- end -}}

{{- define "ledger-lite.storageSecret" -}}
{{- if and (not .Values.minio.enabled) .Values.externalObjectStorage.existingSecret -}}
{{- .Values.externalObjectStorage.existingSecret -}}
{{- else -}}
{{- include "ledger-lite.fullname" . }}-storage
{{- end -}}
{{- end -}}

{{/* envFrom shared by api, worker and report-cron */}}
{{- define "ledger-lite.envFrom" -}}
- configMapRef:
    name: {{ include "ledger-lite.fullname" . }}-config
{{- if eq .Values.cloudProvider "local" }}
- secretRef:
    name: {{ include "ledger-lite.storageSecret" . }}
{{- end }}
{{- end -}}

{{- define "ledger-lite.databaseEnv" -}}
- name: DATABASE_URL
  valueFrom:
    secretKeyRef:
      name: {{ include "ledger-lite.databaseSecret" . }}
      key: DATABASE_URL
{{- end -}}

{{- define "ledger-lite.redisEnv" -}}
- name: REDIS_URL
  valueFrom:
    secretKeyRef:
      name: {{ include "ledger-lite.redisSecret" . }}
      key: REDIS_URL
{{- end -}}

{{/*
Holds api and worker until the database schema is at the version their release expects.
Works on install and upgrade, with a bundled or external database, with or without --wait.
A database that is AHEAD (after a rollback) is accepted.
*/}}
{{- define "ledger-lite.waitForSchema" -}}
- name: wait-for-schema
  image: {{ include "ledger-lite.image" (dict "root" . "image" .Values.migrations.image) | quote }}
  imagePullPolicy: {{ .Values.migrations.image.pullPolicy }}
  command:
    - sh
    - -c
    - |
      until out=$(alembic current --check-heads 2>&1); do
        case "$out" in *"Can't locate revision"*) echo "database schema is newer than this release"; break ;; esac
        echo "waiting for database migrations"
        sleep 3
      done
  env:
    {{- include "ledger-lite.databaseEnv" . | nindent 4 }}
  resources:
    {{- toYaml .Values.migrations.resources | nindent 4 }}
  securityContext:
    {{- include "ledger-lite.containerSecurityContext" . | nindent 4 }}
  volumeMounts:
    - {name: tmp, mountPath: /tmp}
{{- end -}}

{{/* Fail early, with a readable message, on incomplete settings. */}}
{{- define "ledger-lite.validate" -}}
{{- $v := .Values -}}
{{- if not $v.postgresql.enabled -}}
{{- if not $v.externalDatabase.existingSecret -}}
{{- $_ := required "externalDatabase.host is required when postgresql.enabled=false" $v.externalDatabase.host -}}
{{- $_ := required "externalDatabase.username is required when postgresql.enabled=false" $v.externalDatabase.username -}}
{{- $_ := required "externalDatabase.password is required when postgresql.enabled=false" $v.externalDatabase.password -}}
{{- end -}}
{{- end -}}
{{- if and (not $v.valkey.enabled) (not $v.externalRedis.existingSecret) -}}
{{- $_ := required "externalRedis.host is required when valkey.enabled=false" $v.externalRedis.host -}}
{{- end -}}
{{- if eq $v.cloudProvider "local" -}}
{{- if not $v.minio.enabled -}}
{{- $_ := required "externalObjectStorage.endpoint is required when minio.enabled=false" $v.externalObjectStorage.endpoint -}}
{{- if not $v.externalObjectStorage.existingSecret -}}
{{- $_ := required "externalObjectStorage.accessKey is required" $v.externalObjectStorage.accessKey -}}
{{- $_ := required "externalObjectStorage.secretKey is required" $v.externalObjectStorage.secretKey -}}
{{- end -}}
{{- end -}}
{{- else if eq $v.cloudProvider "aws" -}}
{{- $_ := required "aws.region is required when cloudProvider=aws" $v.aws.region -}}
{{- else if eq $v.cloudProvider "gcp" -}}
{{- $_ := required "gcp.projectId is required when cloudProvider=gcp" $v.gcp.projectId -}}
{{- $_ := required "gcp.pubsubTopic is required when cloudProvider=gcp" $v.gcp.pubsubTopic -}}
{{- $_ := required "gcp.pubsubSubscription is required when cloudProvider=gcp" $v.gcp.pubsubSubscription -}}
{{- else if eq $v.cloudProvider "azure" -}}
{{- $_ := required "azure.storageAccountUrl is required when cloudProvider=azure" $v.azure.storageAccountUrl -}}
{{- $_ := required "azure.serviceBusNamespace is required when cloudProvider=azure" $v.azure.serviceBusNamespace -}}
{{- end -}}
{{- end -}}

{{/* Rolls pods when settings or supplied credentials change. Built from values only, so it is stable. */}}
{{- define "ledger-lite.configChecksum" -}}
{{- toJson (list .Values.cloudProvider .Values.config .Values.aws .Values.gcp .Values.azure .Values.postgresql.auth .Values.externalDatabase .Values.valkey.auth .Values.externalRedis .Values.minio.enabled .Values.minio.auth .Values.externalObjectStorage) | sha256sum -}}
{{- end -}}
