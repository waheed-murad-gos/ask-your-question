import { useEffect, useState } from 'react'
import type { FormEvent } from 'react'

type Category = { id: string; name: string }
type Session = { authenticated: boolean; csrfToken: string }
type Answer = { answer: string; sources: { id: number; title: string }[] }
type LibraryDocument = { id: string; title: string; uploadedAt: string; uploadedBy: string | null; uploaded: boolean }
type LibraryCategory = { id: string; name: string; documents: LibraryDocument[] }
type AdminView = 'categories' | 'upload' | 'documents'

async function api<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(`/api/${path}`, init)
  if (!response.ok) {
    const problem = await response.json().catch(() => null) as { detail?: string } | null
    throw new Error(problem?.detail ?? (response.status === 429
      ? 'Too many requests. Wait a moment and try again.'
      : 'The service could not complete the request. Try again later.'))
  }
  return response.status === 204 ? undefined as T : response.json()
}

function json(body: object, csrf?: string): RequestInit {
  return {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', ...(csrf ? { 'X-CSRF-Token': csrf } : {}) },
    body: JSON.stringify(body),
  }
}

function message(error: unknown) {
  return error instanceof Error ? error.message : 'Something went wrong. Try again later.'
}

function CategoryOptions({ categories }: { categories: Category[] }) {
  return categories.map(category => <option key={category.id} value={category.id}>{category.name}</option>)
}

function QuestionPage() {
  const [categories, setCategories] = useState<Category[]>([])
  const [categoryError, setCategoryError] = useState('')
  const [question, setQuestion] = useState('')
  const [category, setCategory] = useState('')
  const [answer, setAnswer] = useState<Answer>()
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    const controller = new AbortController()
    api<Category[]>('categories', { signal: controller.signal }).then(setCategories).catch(() => {
      if (!controller.signal.aborted) setCategoryError('Categories are unavailable. You can still ask across all categories.')
    })
    return () => controller.abort()
  }, [])

  async function ask(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setAnswer(undefined)
    if (!question.trim()) { setError('Enter your question.'); return }
    setBusy(true)
    setError('')
    try { setAnswer(await api<Answer>('ask', json({ question, categoryId: category || null }))) }
    catch (error) { setError(message(error)) }
    finally { setBusy(false) }
  }

  return <>
    <div className="hero">
      <div className="container">
        <p className="eyebrow">GoS Knowledge Expert</p>
        <h1>Ask Your Question</h1>
        <p>Find trusted answers from Government of Saskatchewan information.</p>
      </div>
    </div>
    <div className="container workspace">
      <form className="card" onSubmit={ask} aria-labelledby="question-title">
        <h2 id="question-title">What would you like to know?</h2>
        <label htmlFor="question-category">Category <span>(optional)</span></label>
        <select id="question-category" value={category} onChange={event => setCategory(event.target.value)} disabled={busy}>
          <option value="">All categories</option><CategoryOptions categories={categories} />
        </select>
        {categoryError && <p className="hint" role="status">{categoryError}</p>}
        <label htmlFor="question">Your question</label>
        <textarea id="question" rows={4} maxLength={1500} placeholder="What are the eligibility requirements for this program?"
          value={question} onChange={event => setQuestion(event.target.value)} aria-describedby="privacy-hint" required disabled={busy} />
        <p className="hint" id="privacy-hint">Do not include personal or confidential information.</p>
        <button disabled={busy}>{busy ? 'Looking for an answer…' : 'Get an answer'}</button>
        {error && <p className="error" role="alert">{error}</p>}
      </form>
      <section className="card answer" aria-labelledby="answer-title" aria-live="polite" aria-busy={busy}>
        <h2 id="answer-title">Answer</h2>
        {busy ? <p>Searching the knowledge base…</p> : answer
          ? <>
            <p className="answer-text">{answer.answer}</p>
            {answer.sources.length > 0 && <><h3>Sources</h3><ul className="sources">
              {answer.sources.map(source => <li key={source.id}>[{source.id}] {source.title}</li>)}
            </ul></>}
          </>
          : <p className="hint">Your answer and any supporting sources will appear here.</p>}
        <p className="hint note">AI-generated answers can be incomplete. Verify important details with the source documents or the relevant ministry.</p>
      </section>
    </div>
  </>
}

function LibraryView() {
  const [library, setLibrary] = useState<LibraryCategory[]>()
  const [error, setError] = useState('')
  const [open, setOpen] = useState<Set<string>>(new Set())

  function toggle(id: string) {
    setOpen(current => {
      const next = new Set(current)
      if (!next.delete(id)) next.add(id)
      return next
    })
  }

  useEffect(() => {
    const controller = new AbortController()
    api<LibraryCategory[]>('admin/library', { signal: controller.signal }).then(setLibrary).catch(error => {
      if (!controller.signal.aborted) setError(message(error))
    })
    return () => controller.abort()
  }, [])

  if (error) return <p className="feedback error" role="alert">{error}</p>
  if (!library) return <p role="status">Loading categories and documents…</p>
  if (library.length === 0) return <p className="card library">No categories yet. <a href="/admin">Create a category</a> to get started.</p>
  const total = library.reduce((sum, category) => sum + category.documents.length, 0)
  const dateFormat = new Intl.DateTimeFormat('en-CA', { dateStyle: 'medium', timeStyle: 'short' })

  return <div className="library">
    <p className="hint">{library.length} {library.length === 1 ? 'category' : 'categories'}, {total} {total === 1 ? 'document' : 'documents'}</p>
    {library.map(category => {
      const expanded = open.has(category.id)
      return <section className="card" key={category.id}>
      <h2><button type="button" className="toggle" aria-expanded={expanded} aria-controls={`category-${category.id}`}
        onClick={() => toggle(category.id)}>
        <span className="chevron" aria-hidden="true">{expanded ? '▾' : '▸'}</span>
        {category.name} <span className="count">({category.documents.length})</span>
      </button></h2>
      <div id={`category-${category.id}`} hidden={!expanded}>
      {category.documents.length === 0 ? <p className="hint">No documents uploaded yet.</p> :
        <div className="table-wrap"><table>
          <thead><tr><th scope="col">Document</th><th scope="col">Uploaded by</th><th scope="col">Uploaded on</th><th scope="col">Status</th></tr></thead>
          <tbody>{category.documents.map(document => <tr key={document.id}>
            <td>{document.title}</td>
            <td>{document.uploadedBy ?? 'Unknown'}</td>
            <td>{dateFormat.format(new Date(document.uploadedAt))}</td>
            <td>{document.uploaded
              ? <span className="status ok">Uploaded</span>
              : <span className="status warn" title="The file did not reach storage and is not used for answers.">Incomplete</span>}</td>
          </tr>)}</tbody>
        </table></div>}
      </div>
    </section>
    })}
  </div>
}

function AdminPage({ view }: { view: AdminView }) {
  const [session, setSession] = useState<Session>()
  const [categories, setCategories] = useState<Category[]>([])
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')

  useEffect(() => {
    const controller = new AbortController()
    api<Session>('session', { signal: controller.signal }).then(setSession).catch(error => {
      if (!controller.signal.aborted) setError(message(error))
    })
    return () => controller.abort()
  }, [])
  useEffect(() => {
    if (!session?.authenticated || view === 'documents') return
    const controller = new AbortController()
    api<Category[]>('categories', { signal: controller.signal }).then(setCategories).catch(error => {
      if (!controller.signal.aborted) setError(message(error))
    })
    return () => controller.abort()
  }, [session?.authenticated, view])

  async function perform(action: () => Promise<void>) {
    setBusy(true)
    setNotice('')
    setError('')
    try { await action() }
    catch (error) { setError(message(error)) }
    finally { setBusy(false) }
  }

  function submit(event: FormEvent<HTMLFormElement>, action: (data: FormData) => Promise<void>) {
    event.preventDefault()
    const form = event.currentTarget
    const data = new FormData(form)
    void perform(async () => { await action(data); form.reset() })
  }

  return <div className="container admin">
    <div className="section-heading">
      <div><p className="eyebrow">Knowledge base</p><h1>Administration</h1></div>
      {session?.authenticated && <button className="secondary" disabled={busy} onClick={() => void perform(async () => {
        await api('admin/logout', { method: 'POST', headers: { 'X-CSRF-Token': session.csrfToken } })
        setSession(undefined)
        setSession(await api<Session>('session'))
      })}>Sign out</button>}
    </div>
    {error && <p className="feedback error" role="alert">{error}</p>}
    {notice && <p className="feedback" role="status">{notice}</p>}
    {!session ? !error && <p role="status">Loading session…</p> : !session.authenticated ?
      <form className="card login" onSubmit={event => submit(event, async data => {
        await api('session/login', json({ username: data.get('username'), password: data.get('password') }, session.csrfToken))
        setSession(await api<Session>('session'))
      })}>
        <h2>Administrator sign-in</h2>
        <label htmlFor="username">Username</label>
        <input id="username" name="username" autoComplete="username" maxLength={256} required />
        <label htmlFor="password">Password</label>
        <input id="password" name="password" type="password" autoComplete="current-password" maxLength={1024} required />
        <button disabled={busy}>Sign in</button>
      </form> : <>
      <nav className="subnav" aria-label="Administration">
        <a href="/admin" aria-current={view === 'categories' ? 'page' : undefined}>Categories</a>
        <a href="/admin/upload" aria-current={view === 'upload' ? 'page' : undefined}>Knowledge upload</a>
        <a href="/admin/documents" aria-current={view === 'documents' ? 'page' : undefined}>Category documents</a>
      </nav>
      {view === 'documents' ? <LibraryView /> : view === 'categories' ? <div className="admin-grid">
        <form className="card" onSubmit={event => submit(event, async data => {
          const created = await api<Category>('admin/categories', json({ name: data.get('name') }, session.csrfToken))
          setCategories(current => [...current, created].sort((a, b) => a.name.localeCompare(b.name)))
          setNotice(`Category added: ${created.name}`)
        })}>
          <h2>Create a category</h2>
          <label htmlFor="category-name">Category name</label>
          <input id="category-name" name="name" maxLength={80} required />
          <button disabled={busy}>Add category</button>
        </form>
        <section className="card" aria-labelledby="existing-categories">
          <h2 id="existing-categories">Existing categories</h2>
          {categories.length === 0 ? <p className="hint">No categories yet.</p> :
            <ul className="category-list">{categories.map(category => <li key={category.id}>
              <span>{category.name}</span>
              <button type="button" className="danger" disabled={busy} aria-label={`Delete ${category.name}`}
                onClick={() => {
                  if (!window.confirm(`Delete the category "${category.name}"? This cannot be undone.`)) return
                  void perform(async () => {
                    await api(`admin/categories/${category.id}`, { method: 'DELETE', headers: { 'X-CSRF-Token': session.csrfToken } })
                    setCategories(current => current.filter(c => c.id !== category.id))
                    setNotice(`Category deleted: ${category.name}`)
                  })
                }}>Delete</button>
            </li>)}</ul>}
        </section>
      </div> : <div className="admin-grid single">
        <form className="card" onSubmit={event => submit(event, async data => {
          const file = data.get('file')
          if (!(file instanceof File) || file.size === 0 || file.size > 25 * 1024 * 1024)
            throw new Error('Select one non-empty document of up to 25 MB.')
          const result = await api<{ title: string }>('admin/documents', {
            method: 'POST', headers: { 'X-CSRF-Token': session.csrfToken }, body: data,
          })
          setNotice(`Uploaded ${result.title}. It will be searchable after indexing, usually within a few minutes.`)
        })}>
          <h2>Upload knowledge</h2>
          {categories.length === 0 && <p className="hint">Create a category on the <a href="/admin">Categories</a> tab first.</p>}
          <label htmlFor="upload-category">Category</label>
          <select id="upload-category" name="categoryId" defaultValue="" required>
            <option value="" disabled>Select a category</option><CategoryOptions categories={categories} />
          </select>
          <label htmlFor="document">Document</label>
          <input id="document" name="file" type="file" accept=".pdf,.docx,.txt" aria-describedby="file-hint" required />
          <p className="hint" id="file-hint">PDF with selectable text, Word (.docx), or UTF-8 text. Maximum 25 MB.</p>
          <label className="checkbox"><input type="checkbox" name="approvedForPublicRelease" value="true" required />
            <span>I confirm this document is approved for use in the knowledge base.</span>
          </label>
          <button disabled={busy || categories.length === 0}>Upload document</button>
        </form>
      </div>}
    </>}
  </div>
}

export default function App() {
  const route = window.location.pathname.match(/^\/admin(?:\/(upload|documents))?\/?$/)
  const admin = route !== null
  return <div className="site">
    <a className="skip" href="#main">Skip to main content</a>
    <header className="masthead">
      <div className="container header-content">
        <a className="brand" href="/">GoS <span>Knowledge Expert</span></a>
        <nav aria-label="Main navigation">
          <a href="/" aria-current={!admin ? 'page' : undefined}>Ask a question</a>
          <a href="/admin" aria-current={admin ? 'page' : undefined}>Admin</a>
        </nav>
      </div>
    </header>
    <main id="main" tabIndex={-1}>{admin ? <AdminPage view={(route[1] ?? 'categories') as AdminView} /> : <QuestionPage />}</main>
    <footer><div className="container">Ask Your Question <span>GoS Knowledge Expert</span></div></footer>
  </div>
}
