/**
 * Fast Image History Extension
 * Replicates and upgrades SwarmUI's Image History tab with:
 * - No 1000-item limit (server-side pagination + infinite scroll)
 * - Real-time FileSystemWatcher + WebSocket updates
 * - Disk-cached WebP thumbnails via /FastHistoryThumb
 * - Full EXIF / PNG / XMP / IPTC / SwarmUI metadata search
 */
class FastHistoryBrowser {
    constructor() {
        this.id = 'fast_history';
        this.container = null;
        this.folderTreeDiv = null;
        this.fullContentDiv = null;
        this.headerBar = null;
        this.searchBar = null;
        this.contentDiv = null;
        this.loadMoreBar = null;
        this.emptyStateDiv = null;

        this.folder = localStorage.getItem('fh_folder') || '';
        this.depth = parseInt(localStorage.getItem('fh_depth') || '3', 10);
        if (isNaN(this.depth)) {
            this.depth = 3;
        }
        this.sortBy = localStorage.getItem('fh_sort_by') || 'Date';
        this.sortReverse = localStorage.getItem('fh_sort_reverse') == 'true';
        this.allowAnims = localStorage.getItem('fh_allow_anims') != 'false';
        this.format = localStorage.getItem('fh_format') || 'Thumbnails';
        this.searchQuery = localStorage.getItem('fh_search_query') || '';
        this.searchAllFolders = localStorage.getItem('fh_search_all') != 'false';
        this.mediaType = localStorage.getItem('fh_media_type') || 'all';
        this.starredOnly = localStorage.getItem('fh_starred_only') == 'true';
        this.pageSize = 200;

        this.files = [];
        this.folders = [];
        this.knownFolders = new Set();
        this.totalMatching = 0;
        this.totalIndexed = 0;
        this.hasMore = false;
        this.lastSeq = 0;

        this.openFolders = new Set(['']);
        this.expandPathInTree(this.folder);
        this.activeQueryId = 0;
        this.isLoadingPage = false;
        this.everLoaded = false;
        this.multiSelectActive = false;
        this.selectedNames = new Set();
        this.lastAnchorRelPath = null;

        this.ws = null;
        this.wsConnected = false;
        this.wsReconnectTimer = null;
        this.pendingRefreshTimer = null;
        this.searchScanRefreshTimer = null;
        this.searchDebounceTimer = null;
        this.thumbObserver = null;
        this.sentinelObserver = null;
        this.sentinelElem = null;

        this.barSpot = parseInt(localStorage.getItem('barspot_browser_fast_history') || (window.innerWidth < 768 ? '120' : String(convertRemToPixels(18))), 10);
        this.isPrewarming = false;
        this.isScanning = false;
        this.prewarmDone = 0;
        this.prewarmTotal = 0;
        this.scanProcessed = 0;
        this.scanTotal = 0;
    }

    /** Injects the Fast History tab into GenerateTab's bottom bar before genTabLayout.init() runs. */
    injectTabIntoDOM() {
        let tabList = document.getElementById('bottombartabcollection');
        let tabContent = document.getElementById('t2i_bottom_bar_content');
        if (!tabList || !tabContent) {
            return false;
        }
        if (document.getElementById('fasthistorytabclickable')) {
            return true;
        }

        let li = document.createElement('li');
        li.className = 'nav-item';
        li.setAttribute('role', 'presentation');
        li.setAttribute('data-requiredpermission', 'view_image_history');
        li.innerHTML = `<a class="nav-link translate" id="fasthistorytabclickable" data-bs-toggle="tab" href="#Fast-History-Tab" aria-selected="false" tabindex="-1" role="tab">Fast History</a>`;

        let origHistoryLink = document.getElementById('imagehistorytabclickable');
        if (origHistoryLink && origHistoryLink.parentElement && origHistoryLink.parentElement.parentElement == tabList) {
            origHistoryLink.parentElement.insertAdjacentElement('afterend', li);
        }
        else {
            tabList.appendChild(li);
        }

        let pane = document.createElement('div');
        pane.className = 'tab-pane genpage-bottom-tab';
        pane.id = 'Fast-History-Tab';
        pane.setAttribute('role', 'tabpanel');
        pane.style.height = '100%';
        pane.style.width = '100%';
        pane.innerHTML = `<div class="browser_container fh-browser-container" id="fast_history"></div>`;

        let origHistoryPane = document.getElementById('Image-History-Tab');
        if (origHistoryPane && origHistoryPane.parentElement == tabContent) {
            origHistoryPane.insertAdjacentElement('afterend', pane);
        }
        else {
            tabContent.appendChild(pane);
        }

        if (typeof genTabLayout !== 'undefined' && typeof MovableGenTab !== 'undefined') {
            let navLink = document.getElementById('fasthistorytabclickable');
            if (navLink && !genTabLayout.managedTabs.some(t => t.id == 'Fast-History-Tab')) {
                genTabLayout.managedTabs.push(new MovableGenTab(navLink, genTabLayout));
            }
        }

        return true;
    }

    initAfterSession() {
        this.container = document.getElementById('fast_history');
        if (!this.container) {
            return;
        }
        this.buildShell();
        this.setupObservers();
        this.setupHotkeys();
        this.hookCoreHighlight();
        this.connectWebSocket();

        let tabLink = document.getElementById('fasthistorytabclickable');
        if (tabLink) {
            tabLink.addEventListener('click', () => {
                setTimeout(() => this.onTabShown(), 20);
            });
        }
        let tabPane = document.getElementById('Fast-History-Tab');
        if (tabPane) {
            let mo = new MutationObserver(() => {
                if (tabPane.classList.contains('active') || tabPane.classList.contains('show')) {
                    setTimeout(() => this.onTabShown(), 20);
                }
            });
            mo.observe(tabPane, { attributes: true, attributeFilter: ['class', 'style'] });
        }

        // Load initial index metadata right away so Fast History is instant the moment the user clicks it
        this.loadReset();
    }

    onTabShown() {
        this.applySplitterWidth();
        if (!this.everLoaded) {
            this.loadReset();
            return;
        }
        this.forceCheckVisibleImages();
    }

    buildShell() {
        this.container.innerHTML = '';

        this.folderTreeDiv = createDiv(`${this.id}-foldertree`, 'browser-folder-tree-container');
        let splitter = createDiv(`${this.id}-splitter`, 'browser-folder-tree-splitter splitter-bar');
        this.fullContentDiv = createDiv(`${this.id}-fullcontent`, 'browser-fullcontent-container fh-fullcontent-container');

        this.container.appendChild(this.folderTreeDiv);
        this.container.appendChild(splitter);
        this.container.appendChild(this.fullContentDiv);

        this.applySplitterWidth();
        this.initSplitterDrag(splitter);

        // Unified header bar matching SwarmUI's native browser-header-bar structure
        this.headerBar = createDiv(`${this.id}-header`, 'browser-header-bar fh-header-bar');
        this.headerBar.innerHTML = `
            <select id="fh_format_select" title="Display format" class="browser-format-selector"></select>
            <span class="browser-header-buttons">
                <button id="fh_refresh_btn" class="refresh-button" title="Refresh / Rescan (Shift+Click for full index rebuild)">&#x21BB;</button>
                <button id="fh_up_btn" class="refresh-button" title="Go back up 1 folder" disabled>&#x21d1;</button>
                <button id="fh_multiselect_btn" class="refresh-button browser-multiselect-toggle" title="Toggle multi-select mode">&#10003;</button>
                <select id="fh_multiselect_action" class="browser-format-selector browser-multiselect-action-select" style="display:none;" title="Bulk action">
                    <option value="">Actions...</option>
                </select>
                <span>Depth: <input id="fh_depth_select" class="depth-number-input" type="number" min="0" max="10" value="${this.depth}" title="Depth of subfolders to show (0 = All)" autocomplete="off"></span>
                <div class="input_filter_container bottom_filter">
                    <input id="fh_search_input" type="text" autocomplete="off"
                        placeholder="Search EXIF, prompt, model, lora, sampler, seed..."
                        title="Supports keywords, quotes, -negation, OR, and prefixes like prompt:, neg:, model:, lora:, sampler:, seed:, steps:>20, cfg:, width:, height:, exif:, ext:, starred:true">
                    <span id="fh_search_clear" class="clear_input_icon bottom_filter" title="Clear search">&#x2715;</span>
                </div>
                <button id="fh_search_help_btn" class="refresh-button" type="button" title="EXIF Search Syntax Help">?</button>
                <label for="fh_sort_select">Sort:</label> <select id="fh_sort_select" title="Sort mode">
                    <option value="Date">Date</option>
                    <option value="Created">Created</option>
                    <option value="Name">Name</option>
                    <option value="Size">Size</option>
                    <option value="Resolution">Resolution</option>
                </select>
                <input type="checkbox" id="fh_reverse_cb"> <label for="fh_reverse_cb" title="Reverse sort order">Reverse</label>
                <input type="checkbox" id="fh_anims_cb"> <label for="fh_anims_cb" title="Show animated previews for GIF/WebP/Video">Allow Animation</label>
                <input type="checkbox" id="fh_search_all_cb"> <label for="fh_search_all_cb" title="Search across all folders regardless of currently selected folder">All folders</label>
                <select id="fh_mediatype_select" title="Filter by media type">
                    <option value="all">All Media</option>
                    <option value="image">Images</option>
                    <option value="video">Videos</option>
                    <option value="audio">Audio</option>
                </select>
                <button id="fh_starred_btn" class="basic-button" type="button" title="Show starred items only">&#9733; Starred</button>
                <span class="fh-status-pill" id="fh_status_pill" title="Live filesystem watcher & index status">
                    <span class="fh-live-dot" id="fh_live_dot"></span>
                    <span id="fh_status_text">Connecting...</span>
                </span>
                <button id="fh_prewarm_btn" class="basic-button" type="button" title="Pre-generate cached thumbnails for all indexed images in the background">Cache All Thumbs</button>
            </span>
            <span id="fh_path_breadcrumbs" class="browser-path"></span>
            <span id="fh_count_label" class="browser-header-count"></span>
        `;
        this.searchBar = null;

        this.contentDiv = createDiv(`${this.id}-content`, 'browser-content-container fh-content-container');
        this.emptyStateDiv = createDiv(null, 'fh-empty-state');
        this.emptyStateDiv.style.display = 'none';
        this.loadMoreBar = createDiv(null, 'fh-load-more-bar');
        this.loadMoreBar.style.display = 'none';
        this.sentinelElem = createDiv(null, 'fh-scroll-sentinel');
        this.sentinelElem.style.height = '1px';
        this.sentinelElem.style.width = '100%';

        this.fullContentDiv.appendChild(this.headerBar);
        this.fullContentDiv.appendChild(this.contentDiv);

        this.wireControls();
    }

    wireControls() {
        let formatSel = document.getElementById('fh_format_select');
        for (let fmt of ['Cards', 'Small Cards', 'Big Cards', 'Thumbnails', 'Small Thumbnails', 'Big Thumbnails', 'Giant Thumbnails', 'List', 'Details List']) {
            let opt = document.createElement('option');
            opt.value = fmt;
            opt.innerText = fmt;
            if (fmt == this.format) {
                opt.selected = true;
            }
            formatSel.appendChild(opt);
        }
        formatSel.addEventListener('change', () => {
            this.format = formatSel.value;
            localStorage.setItem('fh_format', this.format);
            this.rerenderLoaded();
        });

        let refreshBtn = document.getElementById('fh_refresh_btn');
        refreshBtn.addEventListener('click', (e) => {
            this.knownFolders.clear();
            genericRequest('FastHistoryRescan', { 'fullRebuild': !!e.shiftKey }, () => {
                this.loadReset();
            });
        });

        let multiBtn = document.getElementById('fh_multiselect_btn');
        multiBtn.addEventListener('click', () => {
            this.setMultiSelectActive(!this.multiSelectActive);
        });

        let multiActionSel = document.getElementById('fh_multiselect_action');
        multiActionSel.addEventListener('change', () => {
            let choice = multiActionSel.value;
            if (!choice) {
                return;
            }
            multiActionSel.value = '';
            this.runBulkAction(choice);
        });

        let depthSel = document.getElementById('fh_depth_select');
        depthSel.value = String(this.depth);
        depthSel.addEventListener('change', () => {
            let parsed = parseInt(depthSel.value, 10);
            this.depth = isNaN(parsed) ? 3 : Math.max(0, Math.min(20, parsed));
            depthSel.value = String(this.depth);
            localStorage.setItem('fh_depth', String(this.depth));
            this.loadReset();
        });

        let sortSel = document.getElementById('fh_sort_select');
        sortSel.value = this.sortBy;
        sortSel.addEventListener('change', () => {
            this.sortBy = sortSel.value;
            localStorage.setItem('fh_sort_by', this.sortBy);
            this.loadReset();
        });

        let revCb = document.getElementById('fh_reverse_cb');
        revCb.checked = this.sortReverse;
        revCb.addEventListener('change', () => {
            this.sortReverse = revCb.checked;
            localStorage.setItem('fh_sort_reverse', String(this.sortReverse));
            this.loadReset();
        });

        let animCb = document.getElementById('fh_anims_cb');
        animCb.checked = this.allowAnims;
        animCb.addEventListener('change', () => {
            this.allowAnims = animCb.checked;
            localStorage.setItem('fh_allow_anims', String(this.allowAnims));
            this.rerenderLoaded();
        });

        let searchInp = document.getElementById('fh_search_input');
        let clearBtn = document.getElementById('fh_search_clear');
        searchInp.value = this.searchQuery;
        clearBtn.style.display = this.searchQuery.length > 0 ? 'block' : 'none';

        searchInp.addEventListener('input', () => {
            this.searchQuery = searchInp.value;
            localStorage.setItem('fh_search_query', this.searchQuery);
            clearBtn.style.display = this.searchQuery.length > 0 ? 'block' : 'none';
            if (this.searchDebounceTimer) {
                clearTimeout(this.searchDebounceTimer);
            }
            this.searchDebounceTimer = setTimeout(() => {
                this.loadReset();
            }, 200);
        });

        searchInp.addEventListener('keydown', (e) => {
            if (e.key == 'Enter') {
                if (this.searchDebounceTimer) {
                    clearTimeout(this.searchDebounceTimer);
                }
                this.loadReset();
            }
            else if (e.key == 'Escape' && searchInp.value.length > 0) {
                searchInp.value = '';
                searchInp.dispatchEvent(new Event('input'));
            }
        });

        clearBtn.addEventListener('click', () => {
            searchInp.value = '';
            searchInp.focus();
            searchInp.dispatchEvent(new Event('input'));
        });

        let helpBtn = document.getElementById('fh_search_help_btn');
        helpBtn.addEventListener('click', (e) => {
            this.showSearchHelp(helpBtn);
        });

        let searchAllCb = document.getElementById('fh_search_all_cb');
        searchAllCb.checked = this.searchAllFolders;
        searchAllCb.addEventListener('change', () => {
            this.searchAllFolders = searchAllCb.checked;
            localStorage.setItem('fh_search_all', String(this.searchAllFolders));
            this.loadReset();
        });

        let mediaSel = document.getElementById('fh_mediatype_select');
        mediaSel.value = this.mediaType;
        mediaSel.addEventListener('change', () => {
            this.mediaType = mediaSel.value;
            localStorage.setItem('fh_media_type', this.mediaType);
            this.loadReset();
        });

        let starredBtn = document.getElementById('fh_starred_btn');
        starredBtn.classList.toggle('fh-btn-active', this.starredOnly);
        starredBtn.addEventListener('click', () => {
            this.starredOnly = !this.starredOnly;
            localStorage.setItem('fh_starred_only', String(this.starredOnly));
            starredBtn.classList.toggle('fh-btn-active', this.starredOnly);
            this.loadReset();
        });

        let prewarmBtn = document.getElementById('fh_prewarm_btn');
        prewarmBtn.addEventListener('click', () => {
            genericRequest('FastHistoryPrewarmThumbs', { 'cancel': this.isPrewarming }, data => {
                this.isPrewarming = !!data.prewarming;
                this.updateStatusDisplay();
            });
        });

        this.contentDiv.addEventListener('scroll', () => {
            this.forceCheckVisibleImages();
            if (this.hasMore && !this.isLoadingPage) {
                if (this.contentDiv.scrollTop + this.contentDiv.clientHeight >= this.contentDiv.scrollHeight - 500) {
                    this.loadMore();
                }
            }
        });
    }

    applySplitterWidth() {
        let minW = window.innerWidth < 768 ? 60 : 100;
        let maxW = Math.max(minW, window.innerWidth - 180);
        let w = Math.min(Math.max(this.barSpot, minW), maxW);
        this.folderTreeDiv.style.width = `${w}px`;
    }

    initSplitterDrag(splitter) {
        let dragging = false;
        splitter.addEventListener('pointerdown', (e) => {
            e.preventDefault();
            e.stopPropagation();
            dragging = true;
            try {
                splitter.setPointerCapture(e.pointerId);
            }
            catch (err) { }
        }, true);
        document.addEventListener('pointermove', (e) => {
            if (!dragging) {
                return;
            }
            let offX = e.pageX - this.container.getBoundingClientRect().left;
            this.barSpot = offX - 4;
            localStorage.setItem('barspot_browser_fast_history', String(this.barSpot));
            this.applySplitterWidth();
        });
        document.addEventListener('pointerup', () => { dragging = false; });
        document.addEventListener('pointercancel', () => { dragging = false; });
    }

    setupObservers() {
        if ('IntersectionObserver' in window) {
            this.thumbObserver = new IntersectionObserver((entries) => {
                for (let entry of entries) {
                    if (entry.isIntersecting) {
                        this.activateThumbImg(entry.target);
                    }
                }
            }, {
                root: this.contentDiv,
                rootMargin: '450px 0px'
            });

            this.sentinelObserver = new IntersectionObserver((entries) => {
                for (let entry of entries) {
                    if (entry.isIntersecting && this.hasMore && !this.isLoadingPage) {
                        this.loadMore();
                    }
                }
            }, {
                root: this.contentDiv,
                rootMargin: '500px 0px'
            });
        }
    }

    activateThumbImg(img) {
        if (!img || !img.dataset || !img.dataset.thumbSrc) {
            return;
        }
        img.src = img.dataset.thumbSrc;
        delete img.dataset.thumbSrc;
        img.classList.remove('fh-lazyload');
        if (this.thumbObserver) {
            this.thumbObserver.unobserve(img);
        }
    }

    forceCheckVisibleImages() {
        if (!this.contentDiv) {
            return;
        }
        let containerRect = this.contentDiv.getBoundingClientRect();
        if (containerRect.height <= 0 || containerRect.width <= 0) {
            return;
        }
        let imgs = this.contentDiv.querySelectorAll('img.fh-lazyload');
        for (let img of imgs) {
            let r = img.getBoundingClientRect();
            if (r.bottom >= containerRect.top - 450 && r.top <= containerRect.bottom + 450) {
                this.activateThumbImg(img);
            }
        }
    }

    expandPathInTree(folderPath) {
        this.openFolders.add('');
        if (!folderPath) {
            return;
        }
        let parts = folderPath.split('/');
        let accum = '';
        for (let p of parts) {
            if (!p) {
                continue;
            }
            accum = accum ? `${accum}/${p}` : p;
            this.openFolders.add(accum);
        }
    }

    navigate(folder) {
        this.folder = (folder || '').replace(/^\/+|\/+$/g, '');
        localStorage.setItem('fh_folder', this.folder);
        this.expandPathInTree(this.folder);
        this.lastAnchorRelPath = null;
        this.clearMultiSelection();
        this.loadReset();
    }

    loadReset(preserveLoadedCount = false) {
        let qid = ++this.activeQueryId;
        this.isLoadingPage = true;
        let reqLimit = preserveLoadedCount ? Math.max(this.pageSize, this.files.length) : this.pageSize;
        genericRequest('FastHistoryList', {
            'path': this.folder,
            'depth': this.depth,
            'sortBy': this.sortBy,
            'sortReverse': this.sortReverse,
            'query': this.searchQuery,
            'searchAllFolders': this.searchAllFolders,
            'mediaType': this.mediaType,
            'starredOnly': this.starredOnly,
            'offset': 0,
            'limit': reqLimit
        }, data => {
            if (qid != this.activeQueryId) {
                return;
            }
            this.isLoadingPage = false;
            this.everLoaded = true;
            this.folders = data.folders || [];
            if (data.allFolders) {
                this.knownFolders = new Set(data.allFolders);
            }
            this.files = data.files || [];
            this.totalMatching = data.totalMatching ?? this.files.length;
            this.totalIndexed = data.totalIndexed ?? this.files.length;
            this.hasMore = !!data.hasMore;
            this.lastSeq = data.seq ?? this.lastSeq;
            this.isScanning = !!data.scanning;
            this.scanProcessed = data.scanProcessed || 0;
            this.scanTotal = data.scanTotal || 0;
            this.isPrewarming = !!data.prewarming;
            this.prewarmDone = data.prewarmDone || 0;
            this.prewarmTotal = data.prewarmTotal || 0;

            this.renderAll();
        }, 0, err => {
            if (qid == this.activeQueryId) {
                this.isLoadingPage = false;
            }
            console.error('[FastImageHistory] List error:', err);
        });
    }

    loadMore(overrideLimit = null) {
        if (this.isLoadingPage || !this.hasMore) {
            return;
        }
        let qid = this.activeQueryId;
        this.isLoadingPage = true;
        this.updateLoadMoreBar();
        let reqLimit = overrideLimit != null ? overrideLimit : this.pageSize;
        genericRequest('FastHistoryList', {
            'path': this.folder,
            'depth': this.depth,
            'sortBy': this.sortBy,
            'sortReverse': this.sortReverse,
            'query': this.searchQuery,
            'searchAllFolders': this.searchAllFolders,
            'mediaType': this.mediaType,
            'starredOnly': this.starredOnly,
            'offset': this.files.length,
            'limit': reqLimit
        }, data => {
            if (qid != this.activeQueryId) {
                return;
            }
            this.isLoadingPage = false;
            let newFiles = data.files || [];
            this.files = this.files.concat(newFiles);
            this.totalMatching = data.totalMatching ?? this.files.length;
            this.totalIndexed = data.totalIndexed ?? this.totalIndexed;
            this.hasMore = !!data.hasMore;
            this.appendTileNodes(newFiles);
            this.updateCountAndLoadMore();
        }, 0, err => {
            if (qid == this.activeQueryId) {
                this.isLoadingPage = false;
                this.updateLoadMoreBar();
            }
        });
    }

    renderAll() {
        this.renderBreadcrumbs();
        this.renderFolderTree();
        this.rerenderLoaded();
        this.updateStatusDisplay();
    }

    renderBreadcrumbs() {
        let upBtn = document.getElementById('fh_up_btn');
        let crumbs = document.getElementById('fh_path_breadcrumbs');
        crumbs.innerHTML = '';
        if (!this.folder) {
            upBtn.disabled = true;
            return;
        }
        upBtn.disabled = false;
        let parts = this.folder.split('/');
        let above = parts.slice(0, -1).join('/');
        upBtn.onclick = () => this.navigate(above);

        let rootSpan = document.createElement('span');
        rootSpan.className = 'path-list-part';
        rootSpan.innerText = 'Root';
        rootSpan.onclick = () => this.navigate('');
        crumbs.appendChild(rootSpan);
        crumbs.appendChild(document.createTextNode('/'));

        let accum = '';
        for (let part of parts) {
            accum = accum ? `${accum}/${part}` : part;
            let target = accum;
            let span = document.createElement('span');
            span.className = 'path-list-part';
            span.innerText = part;
            span.onclick = () => this.navigate(target);
            crumbs.appendChild(span);
            crumbs.appendChild(document.createTextNode('/'));
        }
    }

    renderFolderTree() {
        let scroll = this.folderTreeDiv.scrollTop;
        this.folderTreeDiv.innerHTML = '';

        // Merge current subfolder listing into persistent knownFolders so sibling folders remain navigable
        for (let rel of this.folders) {
            let full = this.folder ? `${this.folder}/${rel}` : rel;
            this.knownFolders.add(full);
        }
        if (this.folder) {
            let parts = this.folder.split('/');
            let accum = '';
            for (let p of parts) {
                accum = accum ? `${accum}/${p}` : p;
                this.knownFolders.add(accum);
            }
        }

        let rootNode = { name: '', fullPath: '', children: new Map() };
        let sortedKnown = [...this.knownFolders].sort((a, b) => b.toLowerCase().localeCompare(a.toLowerCase()));
        for (let full of sortedKnown) {
            let parts = full.split('/');
            let cur = rootNode;
            let accum = '';
            for (let p of parts) {
                if (!p) {
                    continue;
                }
                accum = accum ? `${accum}/${p}` : p;
                if (!cur.children.has(p)) {
                    cur.children.set(p, { name: p, fullPath: accum, children: new Map() });
                }
                cur = cur.children.get(p);
            }
        }

        this.buildFolderNodeDom(this.folderTreeDiv, rootNode, 16);
        this.folderTreeDiv.scrollTop = scroll;
    }

    buildFolderNodeDom(parentDom, node, offsetPx) {
        let span = createSpan(null, 'browser-folder-tree-part');
        span.style.left = `${offsetPx}px`;
        let hasChildren = node.children.size > 0;
        let isOpen = this.openFolders.has(node.fullPath);
        span.innerHTML = `<span class="browser-folder-tree-part-symbol" data-issymbol="true"></span> ${escapeHtml(node.name || 'Root')}`;

        if (hasChildren) {
            span.classList.add(isOpen ? 'browser-folder-tree-part-open' : 'browser-folder-tree-part-closed');
        }
        if (this.folder == node.fullPath) {
            span.classList.add('browser-folder-tree-part-selected');
        }

        span.addEventListener('click', (e) => {
            let clickedSymbol = e.target.dataset.issymbol == 'true' || !!e.target.closest('[data-issymbol="true"]');
            if (clickedSymbol && hasChildren) {
                e.stopPropagation();
                if (isOpen) {
                    this.openFolders.delete(node.fullPath);
                }
                else {
                    this.openFolders.add(node.fullPath);
                }
                this.renderFolderTree();
            }
            else {
                this.navigate(node.fullPath);
            }
        });

        parentDom.appendChild(span);

        if (hasChildren && isOpen) {
            let subContainer = createDiv(null, 'browser-folder-tree-part-container');
            for (let child of node.children.values()) {
                this.buildFolderNodeDom(subContainer, child, offsetPx + 16);
            }
            parentDom.appendChild(subContainer);
        }
    }

    rerenderLoaded() {
        let scroll = this.contentDiv.scrollTop;
        if (this.thumbObserver) {
            this.thumbObserver.disconnect();
        }
        if (this.sentinelObserver) {
            this.sentinelObserver.disconnect();
        }

        this.contentDiv.innerHTML = '';
        this.appendTileNodes(this.files);
        this.contentDiv.appendChild(this.emptyStateDiv);
        this.contentDiv.appendChild(this.loadMoreBar);
        this.contentDiv.appendChild(this.sentinelElem);

        if (this.sentinelObserver) {
            this.sentinelObserver.observe(this.sentinelElem);
        }
        this.updateCountAndLoadMore();
        this.syncMultiSelectHeader();
        this.contentDiv.scrollTop = scroll;
        setTimeout(() => this.forceCheckVisibleImages(), 10);
    }

    appendTileNodes(list) {
        let anchor = this.emptyStateDiv.parentElement == this.contentDiv ? this.emptyStateDiv : null;
        for (let rec of list) {
            let tile = this.createTileElement(rec);
            if (anchor) {
                this.contentDiv.insertBefore(tile, anchor);
            }
            else {
                this.contentDiv.appendChild(tile);
            }
        }
        setTimeout(() => this.forceCheckVisibleImages(), 10);
    }

    encodePathSegments(relPath) {
        return relPath.split('/').map(seg => encodeURIComponent(seg)).join('/');
    }

    getFullMediaUrl(relPath) {
        return `${getImageOutPrefix()}/${relPath}`;
    }

    getThumbUrl(rec) {
        let ext = rec.ext || rec.src.split('.').pop().toLowerCase();
        if (ext == 'html') {
            return 'imgs/html.jpg';
        }
        if (rec.kind == 'audio' || ['wav', 'mp3', 'aac', 'ogg', 'flac'].includes(ext)) {
            return 'imgs/audio_placeholder.jpg';
        }
        let userPrefix = outputAppendUser ? `${encodeURIComponent(user_id)}/` : '';
        let noAnim = this.allowAnims ? 'false' : 'true';
        let ver = `${rec.mtime || 0}_${rec.size || 0}`;
        return `FastHistoryThumb/${userPrefix}${this.encodePathSegments(rec.src)}?v=${encodeURIComponent(ver)}&noanim=${noAnim}`;
    }

    hasRealMetadata(raw) {
        if (!raw) {
            return false;
        }
        let trimmed = String(raw).trim();
        if (!trimmed) {
            return false;
        }
        if (trimmed.startsWith('{')) {
            try {
                let obj = JSON.parse(trimmed);
                if (obj && typeof obj == 'object') {
                    let keys = Object.keys(obj).filter(k => k != 'is_starred');
                    if (keys.length == 0) {
                        return false;
                    }
                }
            }
            catch (e) { }
        }
        return true;
    }

    normalizeClientMetadata(raw, isStarred = false) {
        if (!this.hasRealMetadata(raw)) {
            return '';
        }
        let interpreted = interpretMetadata(raw);
        if (interpreted) {
            return interpreted;
        }
        let rawDisplay = String(raw).trim();
        if (rawDisplay.startsWith('{')) {
            try {
                let parsed = JSON.parse(rawDisplay);
                if (parsed && typeof parsed == 'object' && 'is_starred' in parsed) {
                    isStarred = isStarred || !!parsed.is_starred;
                    delete parsed.is_starred;
                    rawDisplay = JSON.stringify(parsed);
                }
            }
            catch (e) { }
        }
        let wrapper = { 'sui_image_params': {}, 'sui_extra_data': { 'raw metadata': rawDisplay } };
        if (isStarred) {
            wrapper['is_starred'] = true;
        }
        return JSON.stringify(wrapper);
    }

    createTileElement(rec) {
        let fullSrc = this.getFullMediaUrl(rec.src);
        let interpretedMeta = this.normalizeClientMetadata(rec.metadata, !!rec.starred);
        let isStarred = !!rec.starred;
        if (!isStarred && interpretedMeta && interpretedMeta.includes('"is_starred":true')) {
            isStarred = true;
            rec.starred = true;
        }
        let formattedMeta = formatMetadata(interpretedMeta);
        let displayName = this.folder && rec.src.startsWith(this.folder + '/')
            ? rec.src.substring(this.folder.length + 1)
            : rec.src;

        let div = createDiv(null, isStarred ? 'image-block-starred' : '');
        div.dataset.name = rec.src;
        div.dataset.src = fullSrc;
        div.dataset.metadata = interpretedMeta || '';
        div.dataset.batch_id = 'history';
        if (this.selectedNames.has(rec.src)) {
            div.classList.add('browser-multiselect-item-selected');
        }
        if (currentImgSrc && getImageFullSrc(currentImgSrc) == getImageFullSrc(fullSrc)) {
            div.classList.add('image-block-current');
        }

        let img = document.createElement('img');
        img.classList.add('image-block-img-inner', 'fh-lazyload');
        img.dataset.thumbSrc = this.getThumbUrl(rec);
        img.alt = displayName;
        img.addEventListener('click', (e) => {
            if (this.handleMultiSelectClick(div, rec.src, e)) {
                return;
            }
            this.selectItem(rec, div);
        });
        div.appendChild(img);

        let aspectRatio = rec.width > 0 && rec.height > 0 ? (rec.width / rec.height) : null;

        if (this.format.includes('Cards')) {
            div.className += isStarred ? ' model-block model-block-hoverable model-starred' : ' model-block model-block-hoverable';
            if (this.format.startsWith('Small')) { div.classList.add('model-block-small'); }
            else if (this.format.startsWith('Big')) { div.classList.add('model-block-big'); }
            let textBlock = createDiv(null, 'model-descblock');
            textBlock.tabIndex = 0;
            textBlock.innerHTML = `${escapeHtml(displayName)}<br>${formattedMeta}`;
            textBlock.addEventListener('click', (e) => {
                if (this.handleMultiSelectClick(div, rec.src, e)) {
                    return;
                }
            });
            div.appendChild(textBlock);
        }
        else if (this.format.includes('Thumbnails')) {
            div.className += ' image-block image-block-legacy';
            let factor = 8;
            if (this.format.startsWith('Big')) { factor = 15; div.classList.add('image-block-big'); }
            else if (this.format.startsWith('Giant')) { factor = 25; div.classList.add('image-block-giant'); }
            else if (this.format.startsWith('Small')) { factor = 5; div.classList.add('image-block-small'); }
            if (aspectRatio) {
                div.style.width = `${(aspectRatio * factor) + 1}rem`;
            }
            else {
                div.style.width = `${factor + 1}rem`;
                img.addEventListener('load', () => {
                    if (img.naturalWidth > 0 && img.naturalHeight > 0) {
                        let ratio = img.naturalWidth / img.naturalHeight;
                        div.style.width = `${(ratio * factor) + 1}rem`;
                    }
                });
            }
            let textBlock = createDiv(null, 'image-preview-text');
            textBlock.innerText = displayName;
            if (this.format == 'Small Thumbnails' || displayName.length > 40) {
                textBlock.classList.add('image-preview-text-small');
            }
            else if (displayName.length > 20) {
                textBlock.classList.add('image-preview-text-medium');
            }
            else {
                textBlock.classList.add('image-preview-text-large');
            }
            textBlock.addEventListener('click', (e) => {
                if (this.handleMultiSelectClick(div, rec.src, e)) {
                    return;
                }
            });
            div.appendChild(textBlock);
        }
        else if (this.format == 'List') {
            div.className += ' browser-list-entry';
            let textBlock = createSpan(null, 'browser-list-entry-text');
            textBlock.innerText = displayName;
            textBlock.addEventListener('click', (e) => {
                if (this.handleMultiSelectClick(div, rec.src, e)) {
                    return;
                }
                this.selectItem(rec, div);
            });
            div.appendChild(textBlock);
        }
        else if (this.format == 'Details List') {
            img.style.width = '1.3rem';
            div.className += ' browser-details-list-entry';
            let details = [escapeHtml(displayName), formattedMeta.replaceAll('<br>', '&emsp;')];
            let pct = 98 / details.length;
            let imgAdj = 1.3 / details.length;
            for (let detail of details) {
                let textBlock = createSpan(null, 'browser-details-list-entry-text');
                textBlock.style.width = `calc(${pct}% - ${imgAdj}rem)`;
                textBlock.innerHTML = detail;
                textBlock.addEventListener('click', (e) => {
                    if (this.handleMultiSelectClick(div, rec.src, e)) {
                        return;
                    }
                    this.selectItem(rec, div);
                });
                div.appendChild(textBlock);
            }
        }

        let menuBtn = createDiv(null, 'model-block-menu-button');
        menuBtn.innerHTML = '&#x2630;';
        menuBtn.addEventListener('click', (e) => {
            e.stopPropagation();
            let rect = menuBtn.getBoundingClientRect();
            this.openContextMenu(rec, div, rect.left, rect.bottom + 4);
        });
        div.appendChild(menuBtn);

        div.addEventListener('contextmenu', (e) => {
            e.preventDefault();
            e.stopPropagation();
            this.openContextMenu(rec, div, e.clientX, e.clientY);
        });

        if (!this.format.includes('Cards')) {
            div.addEventListener('mouseenter', () => {
                div.title = stripHtmlToText(`${displayName}\n${formattedMeta}`);
            }, { once: true });
        }

        img.addEventListener('dragstart', (e) => {
            chromeIsDumbFileHack(e.dataTransfer.files[0], fullSrc);
            e.dataTransfer.clearData();
            e.dataTransfer.setDragImage(img, 0, 0);
            e.dataTransfer.setData('text/uri-list', fullSrc);
            if (isValidMediaPath(rec.src)) {
                e.dataTransfer.setData(swarmMediaPathDataType, rec.src);
            }
        });

        if (this.thumbObserver) {
            this.thumbObserver.observe(img);
        }

        return div;
    }

    selectItem(rec, div) {
        let fullSrc = div.dataset.src;
        this.lastAnchorRelPath = rec.src;
        lastHistoryImage = fullSrc;
        lastHistoryImageDiv = div;
        if (div && typeof div.scrollIntoView == 'function') {
            div.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        }
        if (this.hasMore && !this.isLoadingPage) {
            let idx = this.files.indexOf(rec);
            if (idx != -1 && idx >= this.files.length - 15) {
                this.loadMore();
            }
        }
        let interpretedExisting = rec.metadata ? interpretMetadata(rec.metadata) : null;
        let needsExifFetch = !this.hasRealMetadata(rec.metadata) || (rec.kind == 'video' && !interpretedExisting);
        let curImg = currentImageHelper.getCurrentImage();
        if (curImg && curImg.dataset.src == fullSrc && !needsExifFetch) {
            curImg.dataset.batch_id = 'history';
            curImg.click();
            return;
        }
        if (rec.src.endsWith('.html')) {
            window.open(fullSrc, '_blank');
        }
        else {
            setCurrentImage(fullSrc, div.dataset.metadata, 'history');
            this.syncCurrentHighlight(fullSrc);
            if (needsExifFetch && !rec._metaFetching) {
                rec._metaFetching = true;
                genericRequest('FastHistoryGetExif', { 'path': rec.src }, data => {
                    rec._metaFetching = false;
                    if (rec.kind == 'video' && (!data || !this.hasRealMetadata(data.rawMetadata))) {
                        console.info('[FastHistory] Video metadata lookup:', rec.src, data);
                    }
                    if (data && this.hasRealMetadata(data.rawMetadata)) {
                        rec.metadata = data.rawMetadata;
                        if (data.width) {
                            rec.width = data.width;
                        }
                        if (data.height) {
                            rec.height = data.height;
                        }
                        let interpreted = this.normalizeClientMetadata(data.rawMetadata, !!rec.starred);
                        div.dataset.metadata = interpreted || '';
                        if (currentImgSrc == fullSrc) {
                            setCurrentImage(fullSrc, div.dataset.metadata, 'history');
                            this.syncCurrentHighlight(fullSrc);
                        }
                    }
                }, 0, () => {
                    rec._metaFetching = false;
                });
            }
        }
    }

    hookCoreHighlight() {
        if (typeof highlightSelectedImage == 'function' && !window._fhHighlightHooked) {
            window._fhHighlightHooked = true;
            let origHighlight = highlightSelectedImage;
            highlightSelectedImage = (src) => {
                origHighlight(src);
                this.syncCurrentHighlight(src);
            };
        }
    }

    syncCurrentHighlight(activeSrc) {
        if (!this.contentDiv) {
            return;
        }
        let normActive = activeSrc ? getImageFullSrc(activeSrc) : null;
        let matchedEl = null;
        for (let el of this.contentDiv.querySelectorAll('[data-name]')) {
            let itemSrc = el.dataset.src || el.dataset.name;
            let normItem = itemSrc ? getImageFullSrc(itemSrc) : null;
            let isMatch = !!(normActive && normItem == normActive);
            el.classList.toggle('image-block-current', isMatch);
            if (el.classList.contains('model-block')) {
                el.classList.toggle('model-selected', isMatch);
            }
            if (isMatch) {
                matchedEl = el;
            }
        }
        if (matchedEl) {
            lastHistoryImage = matchedEl.dataset.src;
            lastHistoryImageDiv = matchedEl;
        }
        else if (typeof lastHistoryImageDiv != 'undefined' && lastHistoryImageDiv && this.contentDiv.contains(lastHistoryImageDiv)) {
            lastHistoryImageDiv = null;
            lastHistoryImage = null;
        }
    }

    openContextMenu(rec, div, x, y) {
        let fullSrc = div.dataset.src;
        let meta = div.dataset.metadata;
        let coreButtons = buttonsForImage(rec.src, fullSrc, meta);
        let selectedFiles = (this.multiSelectActive && this.selectedNames.size > 1)
            ? this.files.filter(f => this.selectedNames.has(f.src))
            : null;
        let hasMulti = !!(selectedFiles && selectedFiles.length > 1);
        let popoverButtons = [];

        popoverButtons.push({
            key: 'Inspect EXIF / Metadata',
            title: 'View full EXIF, PNG chunks, XMP, and SwarmUI metadata for this image.',
            action: () => this.openExifModal(rec.src)
        });
        if (typeof permissions == 'undefined' || permissions.hasPermission('user_delete_image')) {
            popoverButtons.push({
                key: hasMulti ? `Move (${selectedFiles.length})...` : 'Move...',
                title: hasMulti ? `Move ${selectedFiles.length} selected files to another folder (M)` : 'Move this file to another folder (M)',
                action: () => this.openMoveModal(hasMulti ? selectedFiles : [rec])
            });
        }

        for (let b of coreButtons) {
            if (b.multi_only || b.label == 'Inspect EXIF') {
                continue;
            }
            if (b.label == 'Delete') {
                popoverButtons.push({
                    key: hasMulti ? `Delete (${selectedFiles.length})` : 'Delete',
                    title: hasMulti ? `Delete ${selectedFiles.length} selected files` : b.title,
                    action: () => {
                        if (hasMulti) {
                            this.deleteSelectedItems(selectedFiles);
                        }
                        else {
                            this.deleteSingleItem(rec, div);
                        }
                    }
                });
                continue;
            }
            if (b.label == 'Star' || b.label == 'Unstar') {
                popoverButtons.push({
                    key: rec.starred ? 'Unstar' : 'Star',
                    title: b.title,
                    action: () => {
                        toggleStar(rec.src, fullSrc);
                        rec.starred = !rec.starred;
                        div.classList.toggle('image-block-starred', rec.starred);
                        if (div.classList.contains('model-block')) {
                            div.classList.toggle('model-starred', rec.starred);
                        }
                    }
                });
                continue;
            }
            popoverButtons.push({
                key: b.label,
                title: b.title,
                href: b.href,
                is_download: b.is_download,
                action: b.onclick ? () => b.onclick(div) : null
            });
        }

        let popId = 'fh_item_context';
        let existing = document.getElementById(`popover_${popId}`);
        if (existing) {
            if (existing.dataset.visible == 'true') {
                hidePopover(popId);
            }
            existing.remove();
        }

        let menuDiv = createDiv(`popover_${popId}`, 'sui-popover sui_popover_model');
        for (let button of popoverButtons) {
            let buttonElem;
            if (button.href) {
                buttonElem = document.createElement('a');
                buttonElem.href = button.href;
                if (button.is_download) {
                    buttonElem.download = '';
                }
            }
            else {
                buttonElem = document.createElement('div');
            }
            buttonElem.className = 'sui_popover_model_button';
            buttonElem.innerText = button.key;
            if (button.title) {
                buttonElem.title = button.title;
            }
            if (button.action) {
                buttonElem.addEventListener('click', () => {
                    hidePopover(popId);
                    button.action();
                });
            }
            menuDiv.appendChild(buttonElem);
        }
        document.body.appendChild(menuDiv);
        showPopover(popId, x, y);
    }

    deleteSingleItem(rec, div, skipConfirm = false) {
        if (!skipConfirm && !uiImprover.lastShift && getUserSetting('ui.checkifsurebeforedelete', true) && !confirm('Are you sure you want to delete this image?\nHold shift to bypass.')) {
            return;
        }
        let fullSrc = div?.dataset.src || this.getFullMediaUrl(rec.src);
        let curBefore = currentImageHelper.getCurrentImage();
        let isCurPreview = !!(curBefore && curBefore.dataset.src == fullSrc);
        if (isCurPreview) {
            let deleteBehavior = getUserSetting('ui.deleteimagebehavior', 'next');
            let shifted = deleteBehavior == 'nothing' ? false : shiftToNextImagePreview(deleteBehavior == 'next', imageFullView.isOpen());
            if (!shifted && imageFullView.isOpen()) {
                imageFullView.close();
            }
        }
        genericRequest('DeleteImage', { 'path': rec.src }, () => {
            this.removeItemFromView(rec.src);
            let currentImage = currentImageHelper.getCurrentImage();
            if (currentImage && currentImage.dataset.src == fullSrc) {
                setCurrentImage(null);
            }
            let batchDiv = getRequiredElementById('current_image_batch').querySelector(`.image-block[data-src="${fullSrc}"]`);
            if (batchDiv) {
                removeImageBlockFromBatch(batchDiv);
            }
        });
    }

    removeItemFromView(relPath) {
        let idx = this.files.findIndex(f => f.src == relPath);
        if (idx != -1) {
            this.files.splice(idx, 1);
            this.totalMatching = Math.max(0, this.totalMatching - 1);
        }
        this.selectedNames.delete(relPath);
        if (this.contentDiv) {
            let el = this.contentDiv.querySelector(`[data-name="${CSS.escape(relPath)}"]`);
            if (el) {
                el.remove();
            }
        }
        this.updateCountAndLoadMore();
    }

    openExifModal(relPath) {
        genericRequest('FastHistoryGetExif', { 'path': relPath }, data => {
            let backdrop = createDiv(null, 'fh-exif-modal-backdrop');
            let modal = createDiv(null, 'modal-content fh-exif-modal');
            let header = createDiv(null, 'modal-header');
            header.innerHTML = `<h5 class="modal-title">EXIF &amp; Metadata: ${escapeHtml(data.src || relPath)}</h5><button class="basic-button" type="button">Close</button>`;
            let body = createDiv(null, 'modal-body');

            let summaryHtml = '';
            if (data.width && data.height) {
                summaryHtml += `<div><b>Dimensions:</b> ${data.width} &times; ${data.height}`;
                if (data.size) {
                    summaryHtml += ` &emsp; <b>Size:</b> ${(data.size / 1024).toFixed(1)} KB`;
                }
                summaryHtml += `</div>`;
            }
            if (data.rawMetadata) {
                let interpreted = this.normalizeClientMetadata(data.rawMetadata, !!data.starred);
                let formatted = interpreted ? formatMetadata(interpreted) : '';
                if (formatted) {
                    summaryHtml += `<div style="margin-top:0.4rem;"><b>Formatted Parameters:</b></div><div>${formatted}</div>`;
                }
            }

            let tags = data.exifTags || {};
            let tagKeys = Object.keys(tags);
            let tableHtml = '';
            if (tagKeys.length > 0) {
                tableHtml = `<div style="margin-top:0.6rem;"><b>Extracted EXIF / PNG / XMP / IPTC Tags (${tagKeys.length}):</b></div><table class="fh-exif-table">`;
                for (let k of tagKeys) {
                    tableHtml += `<tr><th>${escapeHtml(k)}</th><td>${escapeHtml(String(tags[k]))}</td></tr>`;
                }
                tableHtml += `</table>`;
            }
            else {
                tableHtml = `<div style="margin-top:0.6rem;color:var(--text-soft);">No EXIF / PNG / XMP tags found on this file.</div>`;
            }

            let rawHtml = data.rawMetadata
                ? `<div style="margin-top:0.6rem;"><b>Raw Metadata:</b></div><pre class="fh-exif-pre">${escapeHtml(data.rawMetadata)}</pre>`
                : '';

            body.innerHTML = summaryHtml + tableHtml + rawHtml;
            modal.appendChild(header);
            modal.appendChild(body);
            backdrop.appendChild(modal);
            document.body.appendChild(backdrop);

            let close = () => backdrop.remove();
            header.querySelector('button').addEventListener('click', close);
            backdrop.addEventListener('click', (e) => {
                if (e.target == backdrop) {
                    close();
                }
            });
        });
    }

    showSearchHelp(anchorBtn) {
        let rect = anchorBtn.getBoundingClientRect();
        let pop = new AdvancedPopover('fh_search_help', [], false, rect.left, rect.bottom + 4, document.body, null);
        pop.optionArea.innerHTML = `<div class="fh-help-popover">
            <b>EXIF &amp; Metadata Search Syntax</b><br>
            &bull; <code>cat neon</code> &mdash; both keywords anywhere in EXIF/prompt/tags<br>
            &bull; <code>"best quality"</code> &mdash; exact phrase<br>
            &bull; <code>-blurry</code> &mdash; exclude keyword<br>
            &bull; <code>cat OR fox</code> &mdash; match either clause<br>
            &bull; <code>prompt:portrait</code>, <code>neg:watermark</code><br>
            &bull; <code>model:flux</code>, <code>lora:pixel</code>, <code>sampler:euler</code><br>
            &bull; <code>seed:12345</code>, <code>steps:&gt;=25</code>, <code>cfg:5..8</code><br>
            &bull; <code>width:&gt;=1024</code>, <code>height:1024</code><br>
            &bull; <code>exif:nikon</code>, <code>ext:png</code>, <code>type:video</code><br>
            &bull; <code>starred:true</code>, <code>has:exif</code>, <code>no:metadata</code>
        </div>`;
        pop.fitOptionAreaWidth();
    }

    setMultiSelectActive(active) {
        this.multiSelectActive = active;
        if (!active) {
            this.clearMultiSelection();
        }
        if (this.contentDiv) {
            this.contentDiv.classList.toggle('browser-multiselect-mode', active);
        }
        this.syncMultiSelectHeader();
    }

    clearMultiSelection() {
        this.selectedNames.clear();
        if (this.contentDiv) {
            for (let el of this.contentDiv.querySelectorAll('.browser-multiselect-item-selected')) {
                el.classList.remove('browser-multiselect-item-selected');
            }
        }
        this.syncMultiSelectHeader();
    }

    applyMultiSelectionToDom() {
        if (!this.contentDiv) {
            return;
        }
        for (let el of this.contentDiv.querySelectorAll('[data-name]')) {
            el.classList.toggle('browser-multiselect-item-selected', this.selectedNames.has(el.dataset.name));
        }
    }

    selectRangeTo(relPath) {
        let anchorIdx = this.lastAnchorRelPath ? this.files.findIndex(f => f.src == this.lastAnchorRelPath) : -1;
        let targetIdx = this.files.findIndex(f => f.src == relPath);
        if (anchorIdx != -1 && targetIdx != -1) {
            let start = Math.min(anchorIdx, targetIdx);
            let end = Math.max(anchorIdx, targetIdx);
            for (let i = start; i <= end; i++) {
                this.selectedNames.add(this.files[i].src);
            }
        }
        else {
            this.selectedNames.add(relPath);
            this.lastAnchorRelPath = relPath;
        }
        this.applyMultiSelectionToDom();
    }

    handleMultiSelectClick(div, relPath, event = null) {
        let isShift = !!(event && event.shiftKey);
        let isCtrl = !!(event && (event.ctrlKey || event.metaKey));
        if (!this.multiSelectActive && !isShift && !isCtrl) {
            return false;
        }
        if (event) {
            event.preventDefault();
            event.stopPropagation();
            if (isShift && window.getSelection) {
                window.getSelection().removeAllRanges();
            }
        }
        if (!this.multiSelectActive) {
            this.setMultiSelectActive(true);
            if (isShift) {
                this.selectRangeTo(relPath);
            }
            else if (isCtrl) {
                if (this.lastAnchorRelPath && this.lastAnchorRelPath != relPath) {
                    this.selectedNames.add(this.lastAnchorRelPath);
                }
                this.selectedNames.add(relPath);
                this.lastAnchorRelPath = relPath;
                this.applyMultiSelectionToDom();
            }
            this.syncMultiSelectHeader();
            return true;
        }
        if (isShift) {
            this.selectRangeTo(relPath);
        }
        else {
            if (this.selectedNames.has(relPath)) {
                this.selectedNames.delete(relPath);
            }
            else {
                this.selectedNames.add(relPath);
            }
            this.lastAnchorRelPath = relPath;
            this.applyMultiSelectionToDom();
        }
        this.syncMultiSelectHeader();
        return true;
    }

    syncMultiSelectHeader() {
        let toggleBtn = document.getElementById('fh_multiselect_btn');
        let actionSel = document.getElementById('fh_multiselect_action');
        if (!toggleBtn || !actionSel) {
            return;
        }
        toggleBtn.classList.toggle('browser-multiselect-toggle-active', this.multiSelectActive);
        toggleBtn.innerHTML = this.multiSelectActive ? '&#9745;' : '&#10003;';

        let selectedFiles = this.files.filter(f => this.selectedNames.has(f.src));
        let show = this.multiSelectActive && selectedFiles.length > 0;
        actionSel.style.display = show ? '' : 'none';
        if (!show) {
            return;
        }

        while (actionSel.options.length > 1) {
            actionSel.remove(1);
        }

        let actions = ['Enable Starred', 'Disable Starred'];
        if (permissions.hasPermission('user_delete_image')) {
            actions.push('Delete', 'Move');
        }
        if (selectedFiles.length == 2) {
            actions.push('Compare');
        }
        for (let reg of registeredMediaButtons) {
            if (reg.showInHistory && reg.can_multi && (reg.max_selected == null || selectedFiles.length <= reg.max_selected)) {
                actions.push(reg.name);
            }
        }
        actions.sort((a, b) => a.localeCompare(b));
        for (let label of actions) {
            let opt = document.createElement('option');
            opt.value = label;
            opt.innerText = label;
            actionSel.appendChild(opt);
        }
    }

    runBulkAction(label) {
        let selectedFiles = this.files.filter(f => this.selectedNames.has(f.src));
        if (selectedFiles.length == 0) {
            return;
        }
        if (label == 'Compare' && selectedFiles.length == 2) {
            let items = selectedFiles.map(f => {
                let src = this.getFullMediaUrl(f.src);
                return { src, mediaType: getMediaType(src), metadata: interpretMetadata(f.metadata) };
            });
            let valid = imageCompareHelper.evaluateSelection(items);
            if (valid.state != 'ready') {
                showError(valid.reason || 'Cannot compare current selection.');
                return;
            }
            imageCompareHelper.reset();
            imageCompareHelper.showComparison(items[0], items[1]);
            return;
        }
        if (label == 'Delete') {
            this.deleteSelectedItems(selectedFiles);
            return;
        }
        if (label == 'Move') {
            this.openMoveModal(selectedFiles);
            return;
        }
        if (label == 'Enable Starred' || label == 'Disable Starred') {
            let targetState = label == 'Enable Starred';
            for (let rec of selectedFiles) {
                if (!!rec.starred != targetState) {
                    let fullSrc = this.getFullMediaUrl(rec.src);
                    toggleStar(rec.src, fullSrc);
                    rec.starred = targetState;
                    let div = this.contentDiv.querySelector(`[data-name="${CSS.escape(rec.src)}"]`);
                    if (div) {
                        div.classList.toggle('image-block-starred', targetState);
                        if (div.classList.contains('model-block')) {
                            div.classList.toggle('model-starred', targetState);
                        }
                    }
                }
            }
            return;
        }
        for (let reg of registeredMediaButtons) {
            if (reg.name == label && reg.action) {
                for (let rec of selectedFiles) {
                    reg.action(this.getFullMediaUrl(rec.src));
                }
                break;
            }
        }
    }

    updateCountAndLoadMore() {
        let countEl = document.getElementById('fh_count_label');
        if (countEl) {
            countEl.innerText = this.totalMatching == this.totalIndexed
                ? `${this.totalMatching.toLocaleString()} items`
                : `${this.totalMatching.toLocaleString()} / ${this.totalIndexed.toLocaleString()} items`;
        }

        if (this.files.length == 0) {
            this.emptyStateDiv.style.display = 'block';
            this.emptyStateDiv.innerText = this.searchQuery
                ? `No files matched "${this.searchQuery}".`
                : 'No media files in this folder.';
        }
        else {
            this.emptyStateDiv.style.display = 'none';
        }
        this.updateLoadMoreBar();
    }

    updateLoadMoreBar() {
        if (!this.hasMore) {
            this.loadMoreBar.style.display = 'none';
            return;
        }
        this.loadMoreBar.style.display = 'flex';
        let remaining = Math.max(0, this.totalMatching - this.files.length);
        if (this.isLoadingPage) {
            this.loadMoreBar.innerHTML = `<span>Loading more... (${this.files.length.toLocaleString()} / ${this.totalMatching.toLocaleString()})</span>`;
            return;
        }
        this.loadMoreBar.innerHTML = `
            <span>Showing ${this.files.length.toLocaleString()} of ${this.totalMatching.toLocaleString()}</span>
            <button type="button" class="basic-button" id="fh_load_next_btn">Load Next ${Math.min(this.pageSize, remaining)}</button>
            <button type="button" class="basic-button" id="fh_load_all_btn">Load All (${remaining.toLocaleString()})</button>
        `;
        document.getElementById('fh_load_next_btn')?.addEventListener('click', () => this.loadMore());
        document.getElementById('fh_load_all_btn')?.addEventListener('click', () => this.loadMore(0));
    }

    updateStatusDisplay() {
        let dot = document.getElementById('fh_live_dot');
        let txt = document.getElementById('fh_status_text');
        let prewarmBtn = document.getElementById('fh_prewarm_btn');
        if (!dot || !txt || !prewarmBtn) {
            return;
        }

        dot.classList.remove('fh-live-on', 'fh-live-busy');
        if (this.isScanning) {
            dot.classList.add('fh-live-busy');
            txt.innerText = this.scanTotal > 0
                ? `Indexing ${this.scanProcessed}/${this.scanTotal}`
                : 'Scanning...';
        }
        else if (this.isPrewarming) {
            dot.classList.add('fh-live-busy');
            txt.innerText = `Thumbs ${this.prewarmDone}/${this.prewarmTotal}`;
        }
        else if (this.wsConnected) {
            dot.classList.add('fh-live-on');
            txt.innerText = `Live (${this.totalIndexed.toLocaleString()})`;
        }
        else {
            txt.innerText = 'Reconnecting...';
        }

        prewarmBtn.innerText = this.isPrewarming ? 'Stop Thumb Cache' : 'Cache All Thumbs';
        prewarmBtn.classList.toggle('fh-btn-active', this.isPrewarming);
    }

    connectWebSocket(depth = 0) {
        if (this.wsReconnectTimer) {
            clearTimeout(this.wsReconnectTimer);
            this.wsReconnectTimer = null;
        }
        let wsAddress = getWSAddress();
        if (!wsAddress) {
            this.wsConnected = false;
            this.updateStatusDisplay();
            return;
        }
        try {
            let sock = new WebSocket(`${wsAddress}/FastHistoryWS`);
            this.ws = sock;
            sock.onopen = () => {
                sock.send(JSON.stringify({ 'session_id': session_id }));
                this.wsConnected = true;
                this.updateStatusDisplay();
            };
            sock.onmessage = (event) => {
                let data = JSON.parse(event.data);
                if (data.error_id && data.error_id == 'invalid_session_id') {
                    if (depth < 3) {
                        getSession(() => this.connectWebSocket(depth + 1));
                    }
                    return;
                }
                if (data.error) {
                    console.warn('[FastImageHistory] WS error:', data.error);
                    return;
                }
                this.handleWsMessage(data);
            };
            sock.onerror = () => {
                if (this.ws == sock) {
                    this.scheduleWsReconnect();
                }
            };
            sock.onclose = () => {
                if (this.ws == sock) {
                    this.wsConnected = false;
                    this.updateStatusDisplay();
                    this.scheduleWsReconnect();
                }
            };
        }
        catch (err) {
            this.wsConnected = false;
            this.scheduleWsReconnect();
        }
    }

    scheduleWsReconnect() {
        this.wsConnected = false;
        this.updateStatusDisplay();
        if (this.wsReconnectTimer) {
            return;
        }
        this.wsReconnectTimer = setTimeout(() => {
            this.wsReconnectTimer = null;
            this.connectWebSocket();
        }, 3000);
    }

    handleWsMessage(data) {
        if (!data || !data.type) {
            return;
        }
        if (data.totalIndexed != null) {
            this.totalIndexed = data.totalIndexed;
        }
        if (data.type == 'hello') {
            this.isScanning = !!data.scanning;
            this.scanProcessed = data.scanProcessed || 0;
            this.scanTotal = data.scanTotal || 0;
            this.isPrewarming = !!data.prewarming;
            this.prewarmDone = data.prewarmDone || 0;
            this.prewarmTotal = data.prewarmTotal || 0;
            if (this.everLoaded && ((data.seq && data.seq != this.lastSeq) || (this.files.length == 0 && this.totalIndexed > 0 && !this.searchQuery && !this.starredOnly && this.mediaType == 'all'))) {
                this.scheduleDebouncedRefresh(true);
            }
            this.updateStatusDisplay();
            return;
        }
        if (data.type == 'ping') {
            if (this.everLoaded && this.files.length == 0 && this.totalIndexed > 0 && !this.searchQuery && !this.starredOnly && this.mediaType == 'all') {
                this.scheduleDebouncedRefresh(true);
            }
            this.updateStatusDisplay();
            return;
        }
        if (data.type == 'scan_progress' || data.type == 'prewarm_progress') {
            if (data.progress) {
                this.isScanning = !!data.progress.scanning;
                this.scanProcessed = data.progress.scanProcessed || 0;
                this.scanTotal = data.progress.scanTotal || 0;
                this.isPrewarming = !!data.progress.prewarming;
                this.prewarmDone = data.progress.prewarmDone || 0;
                this.prewarmTotal = data.progress.prewarmTotal || 0;
            }
            if (this.everLoaded && this.files.length == 0 && this.totalIndexed > 0 && !this.searchQuery && !this.starredOnly && this.mediaType == 'all') {
                this.scheduleDebouncedRefresh(true);
            }
            else if (data.type == 'scan_progress' && this.searchQuery && this.isScanning) {
                this.scheduleSearchScanRefresh();
            }
            this.updateStatusDisplay();
            return;
        }
        if (data.type == 'bulk_refresh') {
            if (data.foldersChanged) {
                this.knownFolders.clear();
            }
            if (data.progress) {
                this.isScanning = !!data.progress.scanning;
                this.scanProcessed = data.progress.scanProcessed || 0;
                this.scanTotal = data.progress.scanTotal || 0;
            }
            this.lastSeq = data.seq ?? this.lastSeq;
            this.scheduleDebouncedRefresh(true);
            this.updateStatusDisplay();
            return;
        }
        if (data.type == 'delta') {
            this.lastSeq = data.seq ?? this.lastSeq;
            if (data.removed) {
                for (let rel of data.removed) {
                    this.removeItemFromView(rel);
                }
            }
            if (data.updated) {
                for (let rec of data.updated) {
                    let idx = this.files.findIndex(f => f.src == rec.src);
                    if (idx != -1) {
                        this.files[idx] = rec;
                        let oldEl = this.contentDiv?.querySelector(`[data-name="${CSS.escape(rec.src)}"]`);
                        if (oldEl) {
                            let newEl = this.createTileElement(rec);
                            oldEl.replaceWith(newEl);
                        }
                    }
                }
            }
            if (data.added && data.added.length > 0) {
                // If an active search/non-default sort is open, re-query server to guarantee exact EXIF match & order;
                // otherwise prepend matching new files live at the top for zero-latency feedback!
                if (this.searchQuery || this.starredOnly || this.mediaType != 'all' || this.sortBy != 'Date' || this.sortReverse) {
                    this.scheduleDebouncedRefresh();
                }
                else {
                    let toPrepend = [];
                    for (let rec of data.added) {
                        if (this.matchesCurrentFolderAndDepth(rec.folder) && !this.files.some(f => f.src == rec.src)) {
                            toPrepend.push(rec);
                        }
                    }
                    if (toPrepend.length > 0) {
                        toPrepend.sort((a, b) => (b.mtime || 0) - (a.mtime || 0));
                        this.files = toPrepend.concat(this.files);
                        this.totalMatching += toPrepend.length;
                        let firstChild = this.contentDiv.firstElementChild;
                        for (let rec of toPrepend) {
                            let tile = this.createTileElement(rec);
                            if (firstChild) {
                                this.contentDiv.insertBefore(tile, firstChild);
                            }
                            else {
                                this.contentDiv.appendChild(tile);
                            }
                        }
                        this.syncCurrentHighlight(typeof currentImgSrc != 'undefined' ? currentImgSrc : null);
                        this.updateCountAndLoadMore();
                        setTimeout(() => this.forceCheckVisibleImages(), 10);
                    }
                }
            }
            if (data.foldersChanged) {
                this.knownFolders.clear();
                this.scheduleDebouncedRefresh();
            }
            this.updateStatusDisplay();
        }
    }

    matchesCurrentFolderAndDepth(fileFolder) {
        let base = this.folder || '';
        let f = fileFolder || '';
        if (base == '') {
            if (this.depth <= 0) return true;
            if (f == '') return true;
            return (f.split('/').length) < this.depth;
        }
        if (f == base) return true;
        if (!f.startsWith(base + '/')) return false;
        if (this.depth <= 0) return true;
        let sub = f.substring(base.length + 1);
        return sub.split('/').length < this.depth;
    }

    scheduleDebouncedRefresh(preserveLoadedCount = false) {
        if (this.pendingRefreshTimer) {
            clearTimeout(this.pendingRefreshTimer);
        }
        this.pendingRefreshTimer = setTimeout(() => {
            this.pendingRefreshTimer = null;
            this.loadReset(preserveLoadedCount);
        }, 300);
    }

    scheduleSearchScanRefresh() {
        if (this.searchScanRefreshTimer) {
            return;
        }
        this.searchScanRefreshTimer = setTimeout(() => {
            this.searchScanRefreshTimer = null;
            if (this.searchQuery) {
                this.loadReset(true);
            }
        }, 2000);
    }

    setupHotkeys() {
        window.addEventListener('keydown', (e) => this.handleKeyDown(e));
    }

    isTextEntryElement(el) {
        if (!el) {
            return false;
        }
        let tag = el.tagName;
        return tag == 'INPUT' || tag == 'TEXTAREA' || tag == 'SELECT' || tag == 'OPTION' || !!el.isContentEditable;
    }

    getActiveTileDiv() {
        if (this.contentDiv) {
            let cur = this.contentDiv.querySelector('.image-block-current, .model-selected');
            if (cur) {
                return cur;
            }
        }
        if (typeof lastHistoryImageDiv != 'undefined' && lastHistoryImageDiv && this.contentDiv && this.contentDiv.contains(lastHistoryImageDiv)) {
            return lastHistoryImageDiv;
        }
        return null;
    }

    getActiveItemAndDiv() {
        let div = this.getActiveTileDiv();
        if (!div || !div.dataset || !div.dataset.name) {
            return null;
        }
        let rec = this.files.find(f => f.src == div.dataset.name);
        return rec ? { rec, div } : null;
    }

    deleteSelectedItems(selectedFiles, bypassConfirm = false) {
        if (!selectedFiles || selectedFiles.length == 0) {
            return;
        }
        if (!bypassConfirm && !uiImprover.lastShift && getUserSetting('ui.checkifsurebeforedelete', true) && !confirm(`Delete ${selectedFiles.length} selected items?`)) {
            return;
        }
        for (let rec of selectedFiles) {
            let div = this.contentDiv ? this.contentDiv.querySelector(`[data-name="${CSS.escape(rec.src)}"]`) : null;
            this.deleteSingleItem(rec, div, true);
        }
        this.setMultiSelectActive(false);
    }

    handleKeyDown(kbevent) {
        let openBackdrop = document.querySelector('.fh-exif-modal-backdrop');
        if (openBackdrop) {
            if (kbevent.key == 'Escape') {
                openBackdrop.remove();
                kbevent.preventDefault();
                kbevent.stopPropagation();
            }
            return;
        }
        if (this.isTextEntryElement(kbevent.target) || this.isTextEntryElement(document.activeElement)) {
            return;
        }

        let tabPane = document.getElementById('Fast-History-Tab');
        let isTabVisible = !!(tabPane && tabPane.classList.contains('active') && isVisible(tabPane));
        let activeInFh = !!(this.container && document.activeElement && this.container.contains(document.activeElement));
        let curHistoryInFh = !!(typeof lastHistoryImageDiv != 'undefined' && lastHistoryImageDiv && this.contentDiv && this.contentDiv.contains(lastHistoryImageDiv));
        let isFullViewOpen = typeof imageFullView != 'undefined' && imageFullView.isOpen();

        let inFhContext = curHistoryInFh || activeInFh || (isTabVisible && isFullViewOpen && currentImageHelper.getCurrentImage()?.dataset?.batch_id == 'history');
        if (!inFhContext && !(isTabVisible && document.activeElement?.tagName == 'BODY' && !currentImageHelper.getCurrentImage())) {
            return;
        }

        if (activeInFh && !isFullViewOpen && (kbevent.key == 'ArrowLeft' || kbevent.key == 'ArrowUp' || kbevent.key == 'ArrowRight' || kbevent.key == 'ArrowDown')) {
            kbevent.preventDefault();
            kbevent.stopPropagation();
            let isNext = kbevent.key == 'ArrowRight' || kbevent.key == 'ArrowDown';
            if (curHistoryInFh) {
                shiftToNextImagePreview(isNext, false, true);
            }
            else if (this.contentDiv) {
                let firstTile = this.contentDiv.querySelector('.image-block, .model-block');
                let target = firstTile?.querySelector('.image-block-img-inner, .browser-list-entry-text, .browser-details-list-entry-text');
                if (target) {
                    target.click();
                }
            }
            return;
        }

        if (kbevent.ctrlKey || kbevent.altKey || kbevent.metaKey) {
            return;
        }

        if (kbevent.code == 'Space' || kbevent.key == ' ') {
            kbevent.preventDefault();
            kbevent.stopPropagation();
            if (isFullViewOpen) {
                imageFullView.close();
            }
            else {
                let div = this.getActiveTileDiv();
                if (!div && isTabVisible && this.contentDiv) {
                    div = this.contentDiv.querySelector('.image-block, .model-block');
                }
                if (div && div.dataset && div.dataset.src) {
                    imageFullView.showImage(div.dataset.src, div.dataset.metadata || '', div.dataset.batch_id || 'history');
                }
            }
            return;
        }

        if (kbevent.key == 'Delete') {
            if (typeof permissions != 'undefined' && !permissions.hasPermission('user_delete_image')) {
                return;
            }
            kbevent.preventDefault();
            kbevent.stopPropagation();
            if (this.multiSelectActive && this.selectedNames.size > 0) {
                this.deleteSelectedItems(this.files.filter(f => this.selectedNames.has(f.src)), !!kbevent.shiftKey);
            }
            else {
                let active = this.getActiveItemAndDiv();
                if (active) {
                    this.deleteSingleItem(active.rec, active.div, !!kbevent.shiftKey);
                }
            }
            return;
        }

        if (kbevent.key == 'm' || kbevent.key == 'M') {
            if (typeof permissions != 'undefined' && !permissions.hasPermission('user_delete_image')) {
                return;
            }
            let targets = (this.multiSelectActive && this.selectedNames.size > 0)
                ? this.files.filter(f => this.selectedNames.has(f.src))
                : [];
            if (targets.length == 0) {
                let active = this.getActiveItemAndDiv();
                if (active) {
                    targets = [active.rec];
                }
            }
            if (targets.length == 0) {
                return;
            }
            kbevent.preventDefault();
            kbevent.stopPropagation();
            this.openMoveModal(targets);
        }
    }

    openMoveModal(items) {
        if (!items || items.length == 0) {
            return;
        }
        let existingBackdrop = document.querySelector('.fh-exif-modal-backdrop');
        if (existingBackdrop) {
            existingBackdrop.remove();
        }

        let backdrop = createDiv(null, 'fh-exif-modal-backdrop');
        let modal = createDiv(null, 'modal-content fh-move-modal');
        let header = createDiv(null, 'modal-header');
        header.innerHTML = `<h5 class="modal-title">Move ${items.length} ${items.length == 1 ? 'File' : 'Files'}</h5><button class="basic-button" type="button">Cancel</button>`;
        let body = createDiv(null, 'modal-body');

        let inputRow = createDiv(null, 'fh-move-input-row');
        let destInput = document.createElement('input');
        destInput.type = 'text';
        destInput.value = this.folder || '';
        destInput.placeholder = 'Destination folder (empty = Root, or pick/type subfolder)...';
        let moveBtn = document.createElement('button');
        moveBtn.type = 'button';
        moveBtn.className = 'basic-button';
        moveBtn.innerText = 'Move Here';
        inputRow.appendChild(destInput);
        inputRow.appendChild(moveBtn);

        let listDiv = createDiv(null, 'fh-move-folder-list');
        let allFolders = [''];
        let knownSorted = [...this.knownFolders].sort((a, b) => a.toLowerCase().localeCompare(b.toLowerCase()));
        for (let f of knownSorted) {
            if (f) {
                allFolders.push(f);
            }
        }

        let close = () => backdrop.remove();
        let submit = (folderVal) => {
            let targetFolder = (folderVal ?? destInput.value).replace(/^\/+|\/+$/g, '').trim();
            close();
            this.executeMoveFiles(items, targetFolder);
        };

        let renderFolderList = (filterText) => {
            listDiv.innerHTML = '';
            let q = (filterText || '').trim().toLowerCase();
            let currentDest = destInput.value.replace(/^\/+|\/+$/g, '');
            for (let f of allFolders) {
                let label = f || 'Root';
                if (q && !label.toLowerCase().includes(q)) {
                    continue;
                }
                let row = createDiv(null, 'fh-move-folder-item');
                if (f == currentDest) {
                    row.classList.add('fh-move-folder-item-selected');
                }
                let depth = f ? f.split('/').length : 0;
                row.style.paddingLeft = `${0.6 + depth * 0.9}rem`;
                row.innerText = f ? f.split('/').pop() : 'Root';
                row.title = f || 'Root';
                if (f) {
                    let pathHint = createSpan(null, 'browser-header-count');
                    pathHint.innerText = `(${f})`;
                    row.appendChild(pathHint);
                }
                row.addEventListener('click', () => {
                    destInput.value = f;
                    for (let other of listDiv.querySelectorAll('.fh-move-folder-item-selected')) {
                        other.classList.remove('fh-move-folder-item-selected');
                    }
                    row.classList.add('fh-move-folder-item-selected');
                });
                row.addEventListener('dblclick', () => submit(f));
                listDiv.appendChild(row);
            }
        };

        renderFolderList('');
        destInput.addEventListener('input', () => renderFolderList(destInput.value));
        destInput.addEventListener('keydown', (e) => {
            if (e.key == 'Enter') {
                e.preventDefault();
                submit();
            }
            else if (e.key == 'Escape') {
                e.preventDefault();
                close();
            }
        });
        moveBtn.addEventListener('click', () => submit());
        header.querySelector('button').addEventListener('click', close);
        backdrop.addEventListener('click', (e) => {
            if (e.target == backdrop) {
                close();
            }
        });

        body.appendChild(inputRow);
        body.appendChild(listDiv);
        modal.appendChild(header);
        modal.appendChild(body);
        backdrop.appendChild(modal);
        document.body.appendChild(backdrop);
        destInput.focus();
        destInput.select();
    }

    executeMoveFiles(items, targetFolder) {
        let paths = items.map(r => r.src);
        let curImg = currentImageHelper.getCurrentImage();
        let curSrc = curImg ? curImg.dataset.src : null;
        let movingCurrent = !!(curSrc && items.some(r => this.getFullMediaUrl(r.src) == curSrc));
        if (movingCurrent && !this.matchesCurrentFolderAndDepth(targetFolder)) {
            let deleteBehavior = getUserSetting('ui.deleteimagebehavior', 'next');
            let shifted = deleteBehavior == 'nothing' ? false : shiftToNextImagePreview(deleteBehavior == 'next', imageFullView.isOpen());
            if (!shifted && imageFullView.isOpen()) {
                imageFullView.close();
            }
        }
        genericRequest('FastHistoryMoveFiles', { 'paths': paths, 'targetFolder': targetFolder }, data => {
            if (data.error) {
                showError(data.error);
                return;
            }
            if (data.errors && data.errors.length > 0) {
                showError(data.errors.join('\n'));
            }
            if (data.allFolders) {
                this.knownFolders = new Set(data.allFolders);
                this.renderFolderTree();
            }
            let movedList = data.moved || [];
            if (movedList.length > 0) {
                for (let entry of movedList) {
                    if (!this.matchesCurrentFolderAndDepth(targetFolder)) {
                        this.removeItemFromView(entry.from);
                    }
                }
                if (this.multiSelectActive) {
                    this.setMultiSelectActive(false);
                }
                if (typeof doNoticePopover == 'function') {
                    doNoticePopover(`Moved ${movedList.length} ${movedList.length == 1 ? 'file' : 'files'}`, 'notice-pop-green');
                }
            }
        });
    }
}

let fastHistoryBrowser = new FastHistoryBrowser();
if (fastHistoryBrowser.injectTabIntoDOM()) {
    sessionReadyCallbacks.push(() => {
        fastHistoryBrowser.initAfterSession();
    });
}
if (typeof registerMediaButton == 'function') {
    registerMediaButton('Inspect EXIF', (src) => {
        let relPath = typeof getImageFullSrc == 'function' ? getImageFullSrc(src) : src;
        fastHistoryBrowser.openExifModal(relPath);
    }, 'Inspect EXIF, container metadata, and raw tags via FastImageHistory', null, false, true);
}
