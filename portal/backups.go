package main

import (
	"context"
	"encoding/json"
	"net/http"
	"os"
	"path"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"time"
)

const backupLifetime = 2 * time.Hour

type backupSnapshot struct {
	ID    string `json:"id"`
	At    int64  `json:"at"`
	Bytes int64  `json:"bytes"`
	Files int64  `json:"files"`
}
type backupStatus struct {
	Tree        bool             `json:"tree"`
	Enabled     bool             `json:"enabled"`
	Primary     bool             `json:"primary"`
	Online      bool             `json:"online"`
	CheckedAt   int64            `json:"checkedAt"`
	VerifiedAt  int64            `json:"verifiedAt"`
	LastSuccess int64            `json:"lastSuccess"`
	NextRun     int64            `json:"nextRun"`
	LimitBytes  int64            `json:"limitBytes"`
	UsedBytes   int64            `json:"usedBytes"`
	Error       string           `json:"error"`
	Busy        bool             `json:"busy"`
	Snapshots   []backupSnapshot `json:"snapshots"`
}
type backupRequest struct {
	RootID   string `json:"rootId,omitempty"`
	Job      string `json:"job"`
	Action   string `json:"action"`
	Snapshot string `json:"snapshot,omitempty"`
	Path     string `json:"path,omitempty"`
}
type backupItem struct {
	Path     string `json:"path"`
	Dir      bool   `json:"dir"`
	Size     int64  `json:"size"`
	Modified int64  `json:"modified"`
}
type backupResult struct {
	State string       `json:"state"`
	Items []backupItem `json:"items,omitempty"`
	Path  string       `json:"path,omitempty"`
	Error string       `json:"error,omitempty"`
}
type backupResponse struct {
	backupResult
	Files          int    `json:"files"`
	Dirs           int    `json:"dirs"`
	ManifestSHA256 string `json:"manifestSha256"`
	RootID         string `json:"rootId"`
	Size           int64  `json:"size"`
	SHA256         string `json:"sha256"`
}

var backupMessages = map[string][2]string{
	"tree_many":        {"Лимит папки — 50 000 элементов, 128 уровней и 32 МиБ описания.", "The limit is 50,000 entries, 128 levels and a 32 MiB manifest."},
	"tree_invalid":     {"Папка содержит неподдерживаемые имена, ссылки или повреждённые записи.", "The folder contains unsupported names, links or invalid entries."},
	"tree_conflict":    {"Папка восстановления изменилась. Создайте новую копию.", "The restore folder changed. Start a new copy."},
	"tree_unsupported": {"Обновите службу резервного копирования для восстановления папок.", "Update the backup service to restore folders."},
	"tree_quota":       {"Недостаточно места в общей папке для отдельной копии.", "The shared folder has insufficient space for a separate copy."},
	"tree_large":       {"Объём папки превышает 64 ГиБ.", "The folder exceeds 64 GiB."},
	"offline":          {"Нет связи с резервным сервером.", "The backup server is offline."},
	"stale":            {"Данные о копиях устарели.", "Backup status is out of date."},
	"missing":          {"Снимок или файл не найден.", "Snapshot or file not found."},
	"busy":             {"Дождитесь завершения текущего задания.", "Wait for the current job to finish."},
	"too_large":        {"Восстановление поддерживает файлы до 64 ГиБ.", "Restore supports files up to 64 GiB."},
	"too_many":         {"В папке больше 10 000 элементов.", "This folder has more than 10,000 items."},
	"no_space":         {"Недостаточно места для восстановления.", "Not enough space to restore this file."},
	"failed":           {"Не удалось выполнить задание резервного копирования.", "The backup operation failed."},
}

func backupMessage(r *http.Request, code string) string {
	if code == "" {
		return ""
	}
	msg, ok := backupMessages[code]
	if !ok {
		msg = backupMessages["failed"]
	}
	if english(r) {
		return msg[1]
	}
	return msg[0]
}

var snapshotID = regexp.MustCompile("^[a-f0-9]{64}$")

// Session and root bindings stay in the portal. A worker response on its
// own is never authorization to publish a file.
type backupJob struct {
	backupRequest
	tree               *treeWork
	dir, session, root string
	expires            time.Time
	finished           bool // guarded by backupJobs
}

var backupJobs = struct {
	sync.Mutex
	byID map[string]*backupJob
}{byID: make(map[string]*backupJob)}

func (j *backupJob) file(ext string) string {
	return filepath.Join(j.dir, j.Job+ext)
}

func backupRead(name string, out any, limit int64) error {
	info, err := os.Lstat(name)
	if err != nil {
		return err
	}
	if !info.Mode().IsRegular() || info.Size() > limit {
		return bad
	}
	data, err := os.ReadFile(name)
	if err != nil {
		return err
	}
	return json.Unmarshal(data, out)
}

func backupWrite(name string, value any) error {
	b, err := json.Marshal(value)
	if err != nil {
		return err
	}
	tmp := name + "." + token()[:12] + ".tmp"
	defer os.Remove(tmp)
	if err = os.WriteFile(tmp, b, 0600); err != nil {
		return err
	}
	return os.Rename(tmp, name)
}

func backupRoot(cfg *memberConfig, p string) string {
	root := liveRoot(p)
	for _, f := range cfg.Spaces {
		if f.Name == root {
			if workspace, _ := workspaceField(f.ID); workspace == "" {
				return f.ID
			}
			break
		}
	}
	return ""
}

func validBackupPath(p string) bool {
	if !validPath(p, false) {
		return false
	}
	if p == "/" {
		return true
	}
	for _, part := range strings.Split(p[1:], "/") {
		if !validSendName(part) || strings.HasPrefix(strings.ToLower(part), ".space-") {
			return false
		}
	}
	return true
}

func currentBackupStatus(dir string) backupStatus {
	var status backupStatus
	if dir != "" {
		if backupRead(filepath.Join(dir, "status.json"), &status, 8<<20) != nil {
			status = backupStatus{Error: "offline"}
		}
		if status.CheckedAt > 0 && time.Since(time.UnixMilli(status.CheckedAt)) > 15*time.Minute {
			status.Online = false
			status.Error = "stale"
		}
	}
	status.Enabled = dir != ""
	status.Primary = true
	if status.Snapshots == nil {
		status.Snapshots = []backupSnapshot{}
	}
	return status
}

func (j *backupJob) submit() error {
	backupJobs.Lock()
	defer backupJobs.Unlock()
	active, same := 0, 0
	for id, other := range backupJobs.byID {
		if time.Now().After(other.expires) {
			delete(backupJobs.byID, id)
			continue
		}
		if other.dir != j.dir || other.finished {
			continue
		}
		if _, err := os.Lstat(other.file(".json")); err == nil && other.tree == nil {
			if _, err := os.Lstat(other.file(".data")); os.IsNotExist(err) {
				other.finished = true
				continue
			}
		}
		active++
		if other.Action == j.Action {
			same++
		}
	}
	if active >= 8 || j.Action == "save" && same >= 1 || (j.Action == "restore" || j.tree != nil) && same >= 2 || len(backupJobs.byID) >= 4096 {
		return slow
	}
	if err := backupWrite(j.file(".req"), j.backupRequest); err != nil {
		return err
	}
	backupJobs.byID[j.Job] = j
	return nil
}

func (j *backupJob) read() (backupResponse, error) {
	var response backupResponse
	err := backupRead(j.file(".json"), &response, 16<<20)
	if os.IsNotExist(err) {
		response.State = "queued"
		if _, e := os.Lstat(j.file(".run")); e == nil {
			response.State = "running"
		}
		return response, nil
	}
	return response, err
}

func (j *backupJob) result(cfg *memberConfig) (backupResult, error) {
	if j.Path != "" && j.Path != "/" && backupRoot(cfg, j.Path) != j.root {
		return backupResult{}, denied
	}
	resp, err := j.read()
	if err != nil {
		return backupResult{}, err
	}
	switch resp.State {
	case "ready", "running":
		return backupResult{State: "running"}, nil
	case "queued":
		return backupResult{State: "queued"}, nil
	case "error":
		if resp.Error == "" {
			resp.Error = "failed"
		}
		return backupResult{State: "error", Error: resp.Error}, nil
	case "done":
		result := backupResult{State: "done"}
		switch j.Action {
		case "list":
			if len(resp.Items) > 10000 {
				return backupResult{}, bad
			}
			for _, item := range resp.Items {
				if item.Path == "/" || path.Dir(item.Path) != j.Path || item.Size < 0 {
					return backupResult{}, bad
				}
				if !validBackupPath(item.Path) || j.Path == "/" && (!item.Dir || backupRoot(cfg, item.Path) == "") {
					continue
				}
				result.Items = append(result.Items, item)
			}
		case "restore":
			if resp.Path != j.destination() {
				return backupResult{}, bad
			}
			result.Path = resp.Path
		}
		return result, nil
	}
	return backupResult{}, bad
}

func backupsAPI(w http.ResponseWriter, r *http.Request, c credentials, d map[string]any) error {
	if r.Header.Get("Authorization") != "" || sid(r) == "" {
		return denied
	}
	if limited("backup-api:"+c.u, 240) {
		return slow
	}
	cfg, err := memberReadConfig()
	if err != nil || cfg.Owner != c.u {
		return denied
	}
	if err = authenticate(r, c); err != nil {
		return err
	}
	dir := os.Getenv("SPACE_BACKUP_DIR")
	query := r.URL.Query()
	if r.Method == "GET" && len(query) == 0 {
		status := currentBackupStatus(dir)
		status.Error = backupMessage(r, status.Error)
		respond(w, 200, status)
		return nil
	}
	if dir == "" {
		return problem{503, backupMessage(r, "offline")}
	}
	if r.Method == "GET" {
		if len(query["job"]) != 1 || len(query) != 1 && (len(query) != 2 || len(query["page"]) != 1) {
			return bad
		}
		backupJobs.Lock()
		j := backupJobs.byID[query.Get("job")]
		backupJobs.Unlock()
		if j == nil || j.session != sid(r) || j.dir != dir || time.Now().After(j.expires) {
			return upstreamError(404)
		}
		if j.tree != nil {
			return j.treeStatus(w, r, c, query.Get("page"))
		}
		if len(query) != 1 {
			return bad
		}
		result, err := j.result(cfg)
		if err != nil {
			return err
		}
		result.Error = backupMessage(r, result.Error)
		respond(w, 200, result)
		return nil
	}
	if r.Method != "POST" || len(query) != 0 {
		return bad
	}
	req := backupRequest{Job: token()[:32], Action: field(d, "action"), Snapshot: field(d, "snapshot"), Path: field(d, "path")}
	j := &backupJob{backupRequest: req, session: sid(r), dir: dir, expires: time.Now().Add(backupLifetime)}
	switch req.Action {
	case "save":
		if len(d) != 1 {
			return bad
		}
		if limited("backup-save:"+c.u, 2) {
			return slow
		}
	case "pause", "resume", "restore-tree":
		return treeControl(w, r, c, dir, d)
	case "list", "restore", "tree":
		if len(d) != 3 || !snapshotID.MatchString(req.Snapshot) || !validBackupPath(req.Path) {
			return bad
		}
		if req.Action == "restore" && !validPath(req.Path, true) {
			return bad
		}
		if req.Action == "tree" && req.Path == "/" {
			return bad
		}
		if req.Path != "/" {
			j.root = backupRoot(cfg, req.Path)
			if j.root == "" {
				return denied
			}
		}
		found := false
		status := currentBackupStatus(dir)
		if req.Action == "tree" {
			if !status.Tree {
				return problem{409, backupMessage(r, "tree_unsupported")}
			}
			if _, err := j.treeQuota(c); err != nil {
				return err
			}
			j.RootID = j.root
			j.tree = &treeWork{status: treeResult{State: "queued", Phase: "prepare", Path: j.Path}}
		}
		for _, s := range status.Snapshots {
			if s.ID == req.Snapshot {
				found = true
				break
			}
		}
		if !found {
			return upstreamError(404)
		}
		if limited("backup-request:"+c.u, 60) {
			return slow
		}
	default:
		return bad
	}
	if j.tree != nil {
		j.tree.mu.Lock()
		defer j.tree.mu.Unlock()
	}
	if err = j.submit(); err != nil {
		return err
	}
	if req.Action == "restore" {
		go j.awaitFile(r.Clone(context.Background()), c)
	}
	if j.tree != nil {
		j.startTree(r, c)
	}
	respond(w, 200, map[string]string{"job": req.Job})
	return nil
}
