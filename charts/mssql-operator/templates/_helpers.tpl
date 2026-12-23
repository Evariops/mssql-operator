{{/*
Expand the name of the chart.
*/}}
{{- define "mssql-operator.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "mssql-operator.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{- define "mssql-operator.labels" -}}
helm.sh/chart: {{ include "mssql-operator.name" . }}-{{ .Chart.Version | replace "+" "_" }}
{{ include "mssql-operator.selectorLabels" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{- define "mssql-operator.selectorLabels" -}}
app.kubernetes.io/name: {{ include "mssql-operator.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{/*
The priority class of the operator and breakout pods — priorityClassName, else the one the
chart creates (priorityClass.create), else none.
*/}}
{{- define "mssql-operator.priorityClassName" -}}
{{- if .Values.priorityClassName }}
{{- .Values.priorityClassName }}
{{- else if .Values.priorityClass.create }}
{{- include "mssql-operator.fullname" . }}
{{- end }}
{{- end }}

{{/*
Spread the replicas of a component (operator, breakout) over zones as well as nodes. Soft
(ScheduleAnyway): it never keeps a pod Pending, and nodes without a zone label are simply ignored.
*/}}
{{- define "mssql-operator.topologySpread" -}}
{{- $root := index . 0 }}
{{- $component := index . 1 }}
{{- $custom := index . 2 }}
{{- if $custom }}
{{- toYaml $custom }}
{{- else }}
- maxSkew: 1
  topologyKey: topology.kubernetes.io/zone
  whenUnsatisfiable: ScheduleAnyway
  labelSelector:
    matchLabels:
      {{- include "mssql-operator.selectorLabels" $root | nindent 6 }}
      app.kubernetes.io/component: {{ $component }}
{{- end }}
{{- end }}

{{- define "mssql-operator.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "mssql-operator.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- default "default" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{/*
The API server addresses as a JSON list of CIDRs — networkPolicy.apiServerCidrs, else
the endpoints of the default/kubernetes Service. Empty when the chart cannot read the cluster (helm
template, ArgoCD render): the callers then fall back to an open rule.
*/}}
{{- define "mssql-operator.apiServerCidrs" -}}
{{- $cidrs := list }}
{{- range .Values.networkPolicy.apiServerCidrs }}
{{- $cidrs = append $cidrs . }}
{{- end }}
{{- if not $cidrs }}
{{- $slice := lookup "discovery.k8s.io/v1" "EndpointSlice" "default" "kubernetes" }}
{{- range (default (list) (and $slice $slice.endpoints)) }}
{{- range (default (list) .addresses) }}
{{- $cidrs = append $cidrs (printf "%s/%s" . (ternary "128" "32" (contains ":" .))) }}
{{- end }}
{{- end }}
{{- end }}
{{- toJson $cidrs }}
{{- end }}

{{/*
Egress rule to the API server (443/6443): restricted to its addresses when they are known. The
rule used to open both ports to every destination, so allowExternalHttps=false changed nothing.
*/}}
{{- define "mssql-operator.apiServerEgress" -}}
{{- $cidrs := include "mssql-operator.apiServerCidrs" . | fromJsonArray }}
# Kubernetes API server{{ if not $cidrs }} (addresses unknown at render time: any destination){{ end }}
- ports:
    - port: 443
      protocol: TCP
    - port: 6443
      protocol: TCP
  {{- if $cidrs }}
  to:
    {{- range $cidrs }}
    - ipBlock:
        cidr: {{ . }}
    {{- end }}
  {{- end }}
{{- end }}

{{/*
The operator image: repository@digest when image.digest is set, repository:tag otherwise.
*/}}
{{- define "mssql-operator.image" -}}
{{- if .Values.image.digest -}}
{{ .Values.image.repository }}@{{ .Values.image.digest }}
{{- else -}}
{{ .Values.image.repository }}:{{ .Values.image.tag | default .Chart.AppVersion }}
{{- end -}}
{{- end -}}

{{/*
The .NET settings that must not follow the CPU of the node or a CPU limit the user sets (operator and
breakout containers). gcServer=0: one heap, because the server GC keeps one per core inside the same
memory limit. ForceMinWorkerThreads (hexadecimal: 16 threads): the pool starts with one thread
per core, a single one under a limit of 1 CPU, and then a connection that blocks its thread delays every
other continuation, the renewal of the Lease included, until the pool injects another.
*/}}
{{- define "mssql-operator.dotnetEnv" -}}
- name: DOTNET_gcServer
  value: "0"
- name: DOTNET_ThreadPool_ForceMinWorkerThreads
  value: "0x10"
{{- end }}

{{/*
The probes of the operator and breakout containers. The default timeout of one second turned a slow
API server, or a busy process, into NotReady pods and restarts. The startup probe replaces the fixed
initial delays: the pod is Ready as soon as the process is, and a slow start has a minute.
*/}}
{{- define "mssql-operator.probes" -}}
startupProbe:
  httpGet:
    path: /healthz
    port: http
  periodSeconds: 2
  timeoutSeconds: 5
  failureThreshold: 30
livenessProbe:
  httpGet:
    path: /healthz
    port: http
  periodSeconds: 20
  timeoutSeconds: 5
readinessProbe:
  httpGet:
    path: /readyz
    port: http
  periodSeconds: 10
  timeoutSeconds: 5
{{- end }}

{{/*
"true" when the operator pods sleep before they stop: they serve the webhook, and the cluster knows the
sleep action (enabled by default since Kubernetes 1.30; an older API server refuses the Deployment).
The breakout serves nothing and never needs it.
*/}}
{{- define "mssql-operator.preStopSleep" -}}
{{- and .Values.webhook.enabled (semverCompare ">=1.30.0-0" .Capabilities.KubeVersion.Version) }}
{{- end }}

{{/*
Name of the dedicated breakout Deployment, and of its ServiceAccount and roles.
*/}}
{{- define "mssql-operator.breakoutName" -}}
{{- printf "%s-breakout" (include "mssql-operator.fullname" .) | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
The identities API Priority and Fairness applies to: the operator, and the dedicated breakout, which
fences the pods of a lost node on its own.
*/}}
{{- define "mssql-operator.apfSubjects" -}}
- kind: ServiceAccount
  serviceAccount:
    name: {{ include "mssql-operator.serviceAccountName" . }}
    namespace: {{ .Release.Namespace }}
{{- if and .Values.breakout.enabled .Values.breakout.dedicated }}
- kind: ServiceAccount
  serviceAccount:
    name: {{ include "mssql-operator.breakoutName" . }}
    namespace: {{ .Release.Namespace }}
{{- end }}
{{- end }}
